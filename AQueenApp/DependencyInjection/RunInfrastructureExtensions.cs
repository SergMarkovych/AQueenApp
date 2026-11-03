using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Project;
using AQueen.App.Business.Run;
using AQueen.App.Data.Host;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // Registers the HTTP-surface run infrastructure: the run index, the
    // background execution queue, and the hosted service that drains it.
    public static void AddRunInfrastructure(this IServiceCollection services)
    {
        // EF-backed run index. Singleton — EfRunIndex resolves short-lived
        // contexts per operation via IDbContextFactory, so there is no captive
        // scoped dependency. InMemoryRunIndex remains for tests.
        services.AddSingleton<IRunIndex, EfRunIndex>();

        // AB#821: the project store, same shape and lifetime as the run index (a
        // context per operation via IDbContextFactory). InMemoryProjectStore for tests.
        services.AddSingleton<IProjectStore, EfProjectStore>();

        // AB#826: serializes a project's archive against run starts for it. Singleton: the
        // gates outlive the scoped project and run facades that take them.
        services.AddSingleton<IProjectLifecycleGate, ProjectLifecycleGate>();

        // ADR-0023: the Queen's project-default risk hint. Stateless over the two singletons above.
        services.AddSingleton<IRunRiskHintSource, ProjectRiskHintSource>();

        // ADR-0025: the IDE Ant's task kind for a run. Stateless over the run index.
        services.AddSingleton<IRunTaskKindSource, RunIndexTaskKindSource>();

        // AB#839: the Queen's and the Light-lane auditor's acceptance summary for the run list.
        services.AddSingleton<IRunAcceptanceRecorder, RunIndexAcceptanceRecorder>();

        // ADR-0021: the durable run -> (channel, topic) binding behind the channel map,
        // topic map and owner-bound set below. Same shape and lifetime as the run index.
        services.AddSingleton<IRunBindingStore, EfRunBindingStore>();

        // ADR-0021 D2: receipts for processed inbound Comms messages, so a replay after a
        // restart is skipped. Same shape and lifetime as the run index.
        services.AddSingleton<IInboxReceiptStore, EfInboxReceiptStore>();

        // AB#888: write-once host facts, and the gate that admits a legacy ledger chain only for
        // a run row created before the recorded run-bound cutover. Same shape as the run index.
        services.AddSingleton<IHostMetadataStore, EfHostMetadataStore>();
        services.AddSingleton<ILegacyLedgerGate, RunIndexLegacyLedgerGate>();
        services.AddSingleton<RunQueue>();

        // AB#555: the run-mode execution seam. Singleton — it is stateless and
        // resolves the (scoped) Queen / BaselineRunner from the per-run scope it
        // is handed at dispatch time, so it holds no captive scoped dependency.
        services.AddSingleton<IRunModeDispatcher, RunModeDispatcher>();

        // AB#537: re-enqueue runs interrupted by a previous shutdown/kill. Registered
        // BEFORE RunExecutionService because IHostedService startup is sequential in
        // registration order: RunResumptionService.StartAsync is awaited to completion
        // (its one-shot scan enqueues every candidate) before RunExecutionService.StartAsync
        // is called and the executor begins draining. Resume is side-effect safe via
        // the AB#528 journal replay.
        services.AddHostedService<RunResumptionService>();
        services.AddHostedService<RunExecutionService>();

        // AB#839: fills the run list's verdict for succeeded runs that have none. After the
        // resumption pass, which may close runs as succeeded.
        services.AddHostedService<RunAcceptanceReconciler>();

        // ADR-0021 D3: the Paused lifecycle (pause, answer-resume, stop, expiry). Singleton:
        // it holds the gate that serializes those transitions, over singleton dependencies.
        // The sweeper is its periodic expiry leg.
        services.AddProcessLauncher();
        services.AddSingleton<IWorkingTreeFingerprint, WorkingTreeFingerprint>();

        // AB#857: the New task dialog's uncommitted-changes warning. Singleton: stateless.
        services.AddSingleton<IUncommittedChangesProbe, UncommittedChangesProbe>();

        // ADR-0025 Ship: one Keep / Discard per folder at a time. Singleton: the gates
        // outlive the scoped ShipFacade that takes them.
        services.AddSingleton<IShipFolderGate, ShipFolderGate>();
        services.AddSingleton<IRunPauseService, RunPauseService>();
        services.AddHostedService<PausedRunSweeper>();

        // Pause/resume rendezvous for runs awaiting human free-text input (AB#438).
        // Singleton through the interface: both the engine side (the run executor)
        // and the resolve side (the inbox consumer hosted service) are singletons,
        // so the parked-TCS table must outlive any request scope. Registered here
        // (always-on) rather than behind InboxConsumer:Enabled so the engine seam
        // exists regardless of whether the Telegram inbox is wired.
        services.AddSingleton<IRunInputAwaiter, RunInputAwaiter>();

        // Per-run Telegram forum-topic correlation (AB#453). Singleton for the same
        // reason as IRunInputAwaiter: the inbox consumer sets the mapping on goal
        // start and the completion notifier clears it on finish — both hosted-service
        // singletons that must share one cross-run table.
        services.AddSingleton<IRunTopicMap, RunTopicMap>();

        // Per-run channel correlation (AB#729). Singleton for the same reason as
        // IRunTopicMap: the inbox consumer binds a run to its channel on goal start and
        // the completion notifier / awaiter / approval gate read it — all hosted-service
        // singletons that must share one cross-run table. Always-on so the outbound
        // sites resolve a channel regardless of the inbox flag; an unmapped run (HTTP /
        // single-channel) returns null and the sites fall back to their single ChannelId.
        services.AddSingleton<IRunChannelMap, RunChannelMap>();

        // Owner-feedback seam for inbox-originated runs (AB#455). Singleton for the
        // same reason as IRunInputAwaiter: the inbox consumer registers owner runs on
        // start and RunExecutionService reports their completion — both hosted-service
        // singletons that must share one registry. Always-on (not behind
        // InboxConsumer:Enabled) so the executor's completion call has something to
        // resolve regardless of the inbox flag; it no-ops for unregistered (HTTP) runs.
        services.AddSingleton<IRunCompletionNotifier, OwnerRunCompletionNotifier>();

        // ADR-0022 owner decision 7: the governance_weakening refusal notice. Singleton like
        // the awaiter whose routing it shares; it reaches the owner for every run origin.
        services.AddSingleton<ICompilerRefusalNotifier, CommsCompilerRefusalNotifier>();

        // AB#806: the shared "bind a run to its owner channel" step (channel map, run
        // topic, completion registration, start ack) used by a Telegram /goal and by
        // POST /api/runs carrying a ChannelId. Scoped: it takes the scoped ICommsClient.
        // Always-on so the HTTP path can bind regardless of the inbox flag.
        services.AddScoped<IRunChannelBinder, RunChannelBinder>();

        // AB#857: POST /api/runs records the binding and leaves the Comms calls (topic,
        // start ack) to this queue's hosted drainer, so a slow Comms never holds the start.
        services.AddSingleton<RunAnnouncementQueue>();
        services.AddHostedService<RunAnnouncementService>();

        // Per-run cancellation registry (AB#502). Singleton for the same reason as
        // IRunInputAwaiter: the executor registers a run's linked token on start and
        // the inbox consumer cancels it by run id on /control stop — both hosted-service
        // singletons that must share one table. Always-on so the executor can register
        // regardless of whether the inbox is wired.
        services.AddSingleton<IRunCancellationRegistry, RunCancellationRegistry>();

        // AB#809: the run working-dir allowlist RunFacade checks on every run start
        // (HTTP, web UI, Telegram /goal). Singleton: immutable roots from options, no
        // per-request state.
        services.AddSingleton<IWorkingDirPolicy, WorkingDirPolicy>();
    }
}

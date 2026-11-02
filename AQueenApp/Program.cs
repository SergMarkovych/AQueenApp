using AQueen.App.Business.Run;
using AQueen.App.Cli;
using AQueen.App.Data;
using AQueen.App.Data.Host;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Repair;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueenApp
{
    public class Program
    {
        public static void Main(string[] args)
        {
            // ADR-0024 D3: the owner-run ledger-key verbs run before, and instead of, the host.
            if (LedgerKeyCommand.IsInvocation(args))
            {
                Environment.ExitCode = LedgerKeyCommand.RunAsync(
                    args, LedgerKeyRunsRoot(), new DpapiHostSecretStore(DpapiHostSecretStore.DefaultDirectory), new UserEnvironmentVariables(), Console.Out, CancellationToken.None)
                    .GetAwaiter().GetResult();
                return;
            }

            var host = CreateHostBuilder(args).Build();

            using (var scope = host.Services.CreateScope())
            {
                // Observability for the human-approval safety gate (AB#352): log the
                // effective gated kinds at startup so a misconfigured/empty gate is
                // visible without reading config. Validation already rejected typos.
                var approvalOptions = scope.ServiceProvider.GetRequiredService<IOptions<ApprovalOptions>>().Value;
                var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
                var gatedKinds = approvalOptions.RequireApprovalForActionKinds;
                if (gatedKinds.Count == 0)
                {
                    logger.LogInformation("Approval gate: no actions gated (default-off).");
                }
                else
                {
                    logger.LogInformation("Approval gate: gated action kinds = {GatedActionKinds}.", string.Join(", ", ApprovalGating.Effective(gatedKinds)));
                }

                // AB#715 Phase 3: reading the options validates them, so the bench-only switch on a
                // host that is not Development fails here, before the migration below.
                var laneOptions = scope.ServiceProvider.GetRequiredService<IOptions<GovernanceLaneOptions>>().Value;
                if (scope.ServiceProvider.GetRequiredService<BenchNonIsolatedSwitch>().Present)
                {
                    logger.LogWarning(
                        "{Switch} is ON (bench only): the Light lane runs WITHOUT run-code isolation (AB#845) and every governed run is stamped non-isolated. Light lane enabled: {LightLaneEnabled}.",
                        BenchNonIsolatedSwitch.Argument, laneOptions.LightLaneEnabled);
                }

                // AB#820: resolving the runs root here fixes it for the host's lifetime and names it.
                logger.LogInformation(
                    "Run records: {RunsRoot}; no run may work in this folder, inside it, or in a folder holding it.",
                    scope.ServiceProvider.GetRequiredService<RunsRootPath>().Real);

                // AB#809: the run working-dir allowlist. Off is a back-compat default, so
                // say so loudly; on, flag an inbox default that /goal runs would be denied.
                var workingDirPolicy = scope.ServiceProvider.GetRequiredService<IWorkingDirPolicy>();
                if (!workingDirPolicy.IsEnforced)
                {
                    logger.LogWarning(
                        "Run working-dir guard is OFF: {Section}:{Setting} is not configured, so runs may target any existing directory.",
                        RunWorkspaceOptions.SectionName, nameof(RunWorkspaceOptions.AllowedWorkingRoots));
                }
                else
                {
                    logger.LogInformation("Run working-dir guard: allowed roots = {AllowedRoots}.", string.Join("; ", workingDirPolicy.AllowedRoots));
                    var inboxOptions = scope.ServiceProvider.GetRequiredService<IOptions<InboxConsumerOptions>>().Value;
                    WarnIfUnusableRunDir(
                        workingDirPolicy, logger,
                        $"{InboxConsumerOptions.SectionName}:{nameof(InboxConsumerOptions.DefaultWorkingDir)}",
                        inboxOptions.DefaultWorkingDir,
                        "Telegram /goal runs that fall back to it will be rejected");
                    foreach (var (projectChannel, projectWorkingDir) in inboxOptions.ProjectChannels)
                    {
                        WarnIfUnusableRunDir(
                            workingDirPolicy, logger,
                            $"{InboxConsumerOptions.SectionName}:{nameof(InboxConsumerOptions.ProjectChannels)}:{projectChannel}",
                            projectWorkingDir,
                            "Telegram /goal runs on that channel will be rejected");
                    }
                }

                // AB#818: what an aqueen-fixture.json may copy and run. Off refuses every
                // fixture's reference tests; a missing root admits nothing, so name it.
                var referenceTestsPolicy = scope.ServiceProvider.GetRequiredService<IReferenceTestsPolicy>();
                if (!referenceTestsPolicy.IsEnabled)
                {
                    logger.LogWarning(
                        "Reference tests are OFF: {Section}:{Setting} is not configured, so aqueen-fixture.json reference tests are refused.",
                        ReferenceTestsOptions.SectionName, nameof(ReferenceTestsOptions.HoldoutRoots));
                }
                else
                {
                    logger.LogInformation(
                        "Reference tests: holdout roots = {HoldoutRoots}; allowed commands = {AllowedCommands}.",
                        string.Join("; ", referenceTestsPolicy.HoldoutRoots), string.Join("; ", referenceTestsPolicy.AllowedCommands));
                    foreach (var root in referenceTestsPolicy.HoldoutRoots.Where(root => !Directory.Exists(root)))
                    {
                        logger.LogWarning(
                            "{Section}:{Setting} entry {HoldoutRoot} does not exist; it admits no reference tests.",
                            ReferenceTestsOptions.SectionName, nameof(ReferenceTestsOptions.HoldoutRoots), root);
                    }
                }
            }

            using (var scope = host.Services.CreateScope())
            {
                // Apply the run-index migration on startup. SQLite + a real
                // migration means this also creates the database file on first run.
                var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AQueenContext>>();
                using var context = factory.CreateDbContext();
                context.Database.Migrate();

                // SQLite over the Azure Files SMB mount needs WAL journal mode; the default
                // rollback journal takes exclusive locks that stall/corrupt over SMB. Persisted
                // in the db file, so setting it once on startup is enough. Skip for InMemory.
                if (context.Database.IsSqlite())
                {
                    context.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
                }

                // AB#888: record the run-bound ledger cutover on this build's first start, before any
                // run is created or served. Write-once: a later start reads the recorded value.
                var cutover = LedgerRunBoundCutover.EnsureRecorded(
                    scope.ServiceProvider.GetRequiredService<IHostMetadataStore>(), scope.ServiceProvider.GetRequiredService<TimeProvider>());
                host.Services.GetRequiredService<ILogger<Program>>()
                    .LogInformation("Run-bound ledger cutover: {Cutover:O}; only runs created before it may be read in the legacy chain format.", cutover);
            }

            host.Run();
        }

        // AB#820: the ledger-key verbs run before any host is built, so they read Runs:Root from the
        // same sources Startup does (appsettings.json, the environment's file, environment
        // variables, current directory as the content root), optional here so the verbs still run
        // from any folder. Resolved by RunsRootPath like the host's.
        private static RunsRootPath LedgerKeyRunsRoot()
        {
            var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                ?? Environments.Production;
            var configuration = new ConfigurationBuilder()
                .SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile($"appsettings.{environment}.json", optional: true)
                .AddEnvironmentVariables()
                .Build();
            var options = configuration.GetSection(RunsRootOptions.SectionName)
                .Get<RunsRootOptions>(binder => binder.ErrorOnUnknownConfiguration = true) ?? new RunsRootOptions();
            return RunsRootPath.Resolve(options);
        }

        // AB#809: a configured inbox run dir the guard would refuse is only a warning —
        // the inbox may be disabled — but it is named so the operator can fix it.
        private static void WarnIfUnusableRunDir(
            IWorkingDirPolicy policy, ILogger logger, string setting, string workingDir, string consequence)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                return;
            }

            var verdict = policy.Evaluate(workingDir);
            if (verdict == WorkingDirVerdict.OutsideRoots)
            {
                logger.LogWarning("{Setting} {WorkingDir} is outside the allowed roots; {Consequence}.", setting, workingDir, consequence);
            }
            else if (verdict == WorkingDirVerdict.NotFound)
            {
                logger.LogWarning("{Setting} {WorkingDir} does not exist; {Consequence}.", setting, workingDir, consequence);
            }
        }

        // AB#715 Phase 3: the bench-only --bench-non-isolated switch is taken from the host's own
        // args and removed before the configuration providers see them, so neither appsettings nor
        // env vars nor a config-style argument can set it; the result is a singleton.
        public static IHostBuilder CreateHostBuilder(string[] args)
        {
            var benchSwitch = BenchNonIsolatedSwitch.FromArgs(args ?? [], out var hostArgs);
            return Host.CreateDefaultBuilder(hostArgs)
                .ConfigureServices(services => services.AddSingleton(benchSwitch))
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                })
                // Catch DI registration mistakes (missing dependencies, captive scope leaks)
                // at startup instead of runtime. ValidateOnBuild walks every registration;
                // ValidateScopes prevents singletons from capturing scoped services.
                .UseDefaultServiceProvider((context, options) =>
                {
                    options.ValidateScopes = context.HostingEnvironment.IsDevelopment();
                    options.ValidateOnBuild = true;
                });
        }
    }
}

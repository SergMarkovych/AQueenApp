using System.Globalization;
using System.Text;
using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.Deliberation;

// AB#905: one check the compiler drafted for a run it then refused, kept so the owner can see
// what was proposed. Only these fields are kept, never the model's whole answer.
internal sealed record RefusedDraftCriterion(string Id, string Description, string CheckKind, string Command);

// AB#905: what the owner is shown about a compile that did not let the run start: the checks a
// refused compile drafted (journaled at step 0 under their own kind) and the question a stopped
// clarify could not deliver (the questions_ref of its signed contract.clarify_requested event).
internal static class CompileRecords
{
    internal const string RefusedDraftKind = "compile_refused_draft";

    // A draft is model output: bounded before it is journaled and served.
    internal const int MaxDraftCriteria = 20;
    internal const int MaxDraftText = 500;

    // Read leniently from the model's last compile_contract call, so a draft the compiler could
    // not parse still shows what it held. Empty when no call carried a successCriteria array.
    internal static IReadOnlyList<RefusedDraftCriterion> DraftedCriteria(ModelResponse response)
    {
        if (response?.Content is null)
        {
            return [];
        }

        foreach (var tool in response.Content.OfType<ToolUseBlock>())
        {
            if (Property(tool.Input, "successCriteria") is { ValueKind: JsonValueKind.Array } criteria)
            {
                return [.. criteria.EnumerateArray()
                    .Where(c => c.ValueKind == JsonValueKind.Object)
                    .Take(MaxDraftCriteria)
                    .Select(c => new RefusedDraftCriterion(
                        Text(c, "id"),
                        Text(c, "description"),
                        Property(c, "check") is { } check ? Text(check, "kind") : null,
                        Property(c, "check") is { } withCommand ? Text(withCommand, "command") : null))];
            }
        }
        return [];
    }

    // The drafts journaled for a refused compile; null when the run has none. A journal that does
    // not verify throws JournalVerificationException.
    internal static async Task<IReadOnlyList<RefusedDraftCriterion>> ReadRefusedDraftAsync(RunStore runStore, Ulid runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        var journal = await runStore.ReadJournalAsync(runId, ct).ConfigureAwait(false);
        var entry = journal.LastOrDefault(e => e.StepNumber == ControlPlaneLedger.StepNumber && string.Equals(e.Kind, RefusedDraftKind, StringComparison.Ordinal));
        return entry is null ? null : JsonSerializer.Deserialize<List<RefusedDraftCriterion>>(entry.ResultJson, AQueenJson.Options);
    }

    // The questions of the run's last compile clarify, numbered when there are several; null when
    // it asked none. Throws LedgerChainVerificationException for a ledger that does not verify and
    // ContentIntegrityException for a missing or altered question blob.
    internal static async Task<string> ReadLastClarifyQuestionAsync(RunStore runStore, IContentStore contentStore, Ulid runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(contentStore);
        var ledger = await runStore.ReadLedgerAsync(runId, ct).ConfigureAwait(false);
        var requested = ledger.LastOrDefault(e =>
            ControlPlaneLedger.IsControlPlane(e)
            && string.Equals(e.ActorId, ControlPlaneLedger.CompilerActorId, StringComparison.Ordinal)
            && string.Equals(e.ObservedState?.SchemaRef, ControlPlaneLedger.ClarifyRequested, StringComparison.Ordinal));
        if (requested is null || Text(requested.ObservedState.Payload, "questions_ref") is not { } questionsRef)
        {
            return null;
        }

        var bytes = await contentStore.GetAsync(runId, questionsRef, ct).ConfigureAwait(false);
        var questions = (JsonSerializer.Deserialize<List<string>>(bytes, AQueenJson.Options) ?? [])
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .ToList();
        if (questions.Count <= 1)
        {
            return questions.SingleOrDefault();
        }

        var sb = new StringBuilder();
        for (var i = 0; i < questions.Count; i++)
        {
            sb.Append(i == 0 ? string.Empty : "\n").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(". ").Append(questions[i]);
        }
        return sb.ToString();
    }

    private static JsonElement? Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }
        return null;
    }

    private static string Text(JsonElement element, string name)
    {
        if (Property(element, name) is not { ValueKind: JsonValueKind.String } value)
        {
            return null;
        }

        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        return text.Length <= MaxDraftText ? text : string.Concat(text.AsSpan(0, MaxDraftText), "…");
    }
}

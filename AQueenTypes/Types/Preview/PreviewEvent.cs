using System.Globalization;
using System.Text.Json.Serialization;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.Types.Preview;

// ADR-0025 AD-2 (AB#915): one event of a preview record (runs/previews/<previewId>/record.jsonl).
// The set is closed: Created is written once, first, by the store itself; the others are what the
// preview job appends. A model-calling event carries its cost (Usage, in USD); Refused carries one
// only when a model call refused, not a deterministic check.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "event")]
[JsonDerivedType(typeof(Created), typeDiscriminator: "created")]
[JsonDerivedType(typeof(Drafted), typeDiscriminator: "drafted")]
[JsonDerivedType(typeof(ClarifyRequested), typeDiscriminator: "clarify_requested")]
[JsonDerivedType(typeof(ClarifyAnswered), typeDiscriminator: "clarify_answered")]
[JsonDerivedType(typeof(Refused), typeDiscriminator: "refused")]
[JsonDerivedType(typeof(Approved), typeDiscriminator: "approved")]
public abstract record PreviewEvent
{
    public const string UsageCurrency = "USD";

    private PreviewEvent()
    {
    }

    // BaselineFingerprint is null when the folder could not be fingerprinted; a null one is never
    // equal to anything (AD-2 (3)).
    public sealed record Created : PreviewEvent
    {
        public Created(string projectDir, string baselineFingerprint)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(projectDir);
            ProjectDir = projectDir;
            BaselineFingerprint = baselineFingerprint;
        }

        public string ProjectDir { get; }

        public string BaselineFingerprint { get; }
    }

    public sealed record Drafted : PreviewEvent
    {
        public Drafted(ContractDraft draft, string baselineFingerprint, ModelUsage usage)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ThrowIfNotCost(usage, nameof(usage));
            Draft = draft;
            BaselineFingerprint = baselineFingerprint;
            Usage = usage;
        }

        public ContractDraft Draft { get; }

        public string BaselineFingerprint { get; }

        public ModelUsage Usage { get; }
    }

    public sealed record ClarifyRequested : PreviewEvent
    {
        public ClarifyRequested(IReadOnlyList<string> questions, ModelUsage usage)
        {
            ArgumentNullException.ThrowIfNull(questions);
            if (questions.Count is 0 or > CompileOutcome.MaxClarifyQuestions || questions.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException(
                    $"a clarify carries 1..{CompileOutcome.MaxClarifyQuestions} non-blank questions (was {questions.Count})", nameof(questions));
            }

            ThrowIfNotCost(usage, nameof(usage));
            Questions = [.. questions];
            Usage = usage;
        }

        public IReadOnlyList<string> Questions { get; }

        public ModelUsage Usage { get; }
    }

    public sealed record ClarifyAnswered : PreviewEvent
    {
        public ClarifyAnswered(IReadOnlyList<PreviewClarifyAnswer> answers)
        {
            ArgumentNullException.ThrowIfNull(answers);
            if (answers.Count == 0 || answers.Any(a => a is null))
            {
                throw new ArgumentException("a clarify answer carries at least one answer", nameof(answers));
            }

            Answers = [.. answers];
        }

        public IReadOnlyList<PreviewClarifyAnswer> Answers { get; }
    }

    public sealed record Refused : PreviewEvent
    {
        public Refused(CompileRefusalCode code, string reason, ModelUsage usage = null)
        {
            if (!Enum.IsDefined(code))
            {
                throw new ArgumentOutOfRangeException(nameof(code), code, "refusal code is outside the ADR-0022 catalogue");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            if (usage is not null)
            {
                ThrowIfNotCost(usage, nameof(usage));
            }

            Code = code;
            Reason = reason;
            Usage = usage;
        }

        public CompileRefusalCode Code { get; }

        public string Reason { get; }

        public ModelUsage Usage { get; }
    }

    // The draft as the owner approved it, edits included.
    public sealed record Approved : PreviewEvent
    {
        public Approved(ContractDraft draft)
        {
            ArgumentNullException.ThrowIfNull(draft);
            Draft = draft;
        }

        public ContractDraft Draft { get; }
    }

    private static void ThrowIfNotCost(ModelUsage usage, string paramName)
    {
        ArgumentNullException.ThrowIfNull(usage, paramName);
        if (!string.Equals(usage.Cost.Currency, UsageCurrency, StringComparison.Ordinal)
            || !decimal.TryParse(usage.Cost.Amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
        {
            throw new ArgumentException(
                $"a model call's cost is a non-negative {UsageCurrency} amount (was '{usage.Cost.Currency} {usage.Cost.Amount}')", paramName);
        }
    }
}

public sealed record PreviewClarifyAnswer
{
    public PreviewClarifyAnswer(string question, string answer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentException.ThrowIfNullOrWhiteSpace(answer);
        Question = question;
        Answer = answer;
    }

    public string Question { get; }

    public string Answer { get; }
}

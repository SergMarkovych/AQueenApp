using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public abstract record CompileOutcome
{
    public const int MaxClarifyQuestions = 3;

    private CompileOutcome()
    {
    }

    public sealed record Compiled : CompileOutcome
    {
        public Compiled(ExecutionContract contract)
        {
            ArgumentNullException.ThrowIfNull(contract);
            Contract = contract;
        }

        public ExecutionContract Contract { get; }
    }

    public sealed record Clarify : CompileOutcome
    {
        public Clarify(IReadOnlyList<string> questions)
            : this(questions, [])
        {
        }

        public Clarify(IReadOnlyList<string> questions, IReadOnlyList<AmbiguityTrigger> triggers)
        {
            ArgumentNullException.ThrowIfNull(questions);
            ArgumentNullException.ThrowIfNull(triggers);
            if (triggers.Any(t => !Enum.IsDefined(t)))
            {
                throw new ArgumentOutOfRangeException(nameof(triggers), "trigger is outside the spec 06 §2 catalogue");
            }
            if (questions.Count is 0 or > MaxClarifyQuestions)
            {
                throw new ArgumentException(
                    $"clarify carries 1..{MaxClarifyQuestions} questions (was {questions.Count})", nameof(questions));
            }
            if (questions.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException("clarify questions must be non-blank", nameof(questions));
            }
            Questions = [.. questions];
            Triggers = [.. triggers.Distinct()];
        }

        public IReadOnlyList<string> Questions { get; }

        public IReadOnlyList<AmbiguityTrigger> Triggers { get; }
    }

    public sealed record Refused : CompileOutcome
    {
        public Refused(CompileRefusalCode code, string detail)
        {
            if (!Enum.IsDefined(code))
            {
                throw new ArgumentOutOfRangeException(nameof(code), code, "refusal code is outside the ADR-0022 catalogue");
            }
            ArgumentException.ThrowIfNullOrWhiteSpace(detail);
            Code = code;
            Detail = detail;
        }

        public CompileRefusalCode Code { get; }

        public string Detail { get; }
    }
}

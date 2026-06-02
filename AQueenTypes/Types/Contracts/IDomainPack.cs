namespace AQueen.Types.Contracts;

public interface IDomainPack
{
    string DomainId { get; }
    IReadOnlyList<VerificationRule> VerificationRules { get; }
}

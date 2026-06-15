namespace AQueen.Types.Configurations
{
    // Config for the intent -> Task Contract compiler (AB#531). MaxAttempts caps
    // the validate-and-regenerate loop: the compiler asks the model for a contract
    // draft, validates it, and on violations feeds them back and retries up to this
    // many times before giving up with a ContractCompilationException.
    public class ContractCompilerOptions
    {
        public const string SectionName = "ContractCompiler";

        public int MaxAttempts { get; set; } = 3;
    }
}

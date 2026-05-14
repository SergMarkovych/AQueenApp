using System.Diagnostics.CodeAnalysis;

namespace AQueen.Messages
{
    public class Result
    {
        public bool IsSuccess { get; init; }
        public ResultError Error { get; init; }

        public static Result Ok() => new() { IsSuccess = true };
        public static Result Fail(string code, string message) => new()
        {
            IsSuccess = false,
            Error = new ResultError { Code = code, Message = message },
        };
    }

    // Static factories on Result<T> trip CA1000. Suppressed: factories construct
    // values of the same generic type — the canonical Result<T> pattern.
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
        Justification = "Result<T> factories construct values of the same generic type.")]
    public class Result<T>
    {
        public bool IsSuccess { get; init; }
        public T Value { get; init; }
        public ResultError Error { get; init; }

        public static Result<T> Ok(T value) => new() { IsSuccess = true, Value = value };
        public static Result<T> Fail(string code, string message) => new()
        {
            IsSuccess = false,
            Error = new ResultError { Code = code, Message = message },
        };
    }

    public class ResultError
    {
        public string Code { get; init; }
        public string Message { get; init; }
    }
}

namespace AQueen.App.Data.Runs
{
    // AB#857: IRunIndex.Register was given an Idempotency-Key another run already holds.
    // No run was registered; the caller reloads the holder with FindByIdempotencyKey.
    public sealed class DuplicateIdempotencyKeyException : Exception
    {
        public DuplicateIdempotencyKeyException(string idempotencyKey, Exception innerException = null)
            : base($"Idempotency-Key {idempotencyKey} is already held by a run.", innerException)
        {
            IdempotencyKey = idempotencyKey;
        }

        public string IdempotencyKey { get; }
    }
}

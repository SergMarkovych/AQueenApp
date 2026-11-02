namespace AQueen.App.Data.Host
{
    // AB#888: write-once host facts. GetOrAdd stores value under key only when the key has none,
    // and returns whatever the store holds for it, so of several writers racing on one key all
    // see the single value that won. A stored value is never updated.
    public interface IHostMetadataStore
    {
        string GetOrAdd(string key, string value);
    }
}

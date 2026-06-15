namespace A09_UrlBuilder;

public sealed class UrlBuilder
{
    private readonly string _baseUrl;
    private readonly List<(string Key, string Value)> _query = new();

    public UrlBuilder(string baseUrl)
    {
        _baseUrl = baseUrl;
    }

    public UrlBuilder Add(string key, string value)
    {
        _query.Add((key, value));
        return this;
    }

    public string Build()
    {
        if (_query.Count == 0)
        {
            return _baseUrl;
        }

        var pairs = _query.Select(q => QueryEncoder.Pair(q.Key, q.Value));
        return $"{_baseUrl}&{string.Join("&", pairs)}";
    }
}

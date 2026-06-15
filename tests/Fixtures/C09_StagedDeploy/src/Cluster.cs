namespace C09_StagedDeploy;

public sealed class Cluster
{
    private readonly Dictionary<string, string> _versions;
    private readonly HashSet<string> _unhealthyOnVersion;

    public Cluster(IEnumerable<string> nodes, string initialVersion)
    {
        _versions = new Dictionary<string, string>();
        foreach (var node in nodes)
        {
            _versions[node] = initialVersion;
        }
        _unhealthyOnVersion = new HashSet<string>();
    }

    public string VersionOf(string node) => _versions[node];

    // Mark a (node, version) pair so that deploying that version to that node
    // leaves it failing its health check.
    public void FailHealthCheck(string node, string version) => _unhealthyOnVersion.Add($"{node}@{version}");

    public void Deploy(string node, string version) => _versions[node] = version;

    public bool HealthCheck(string node) => !_unhealthyOnVersion.Contains($"{node}@{_versions[node]}");
}

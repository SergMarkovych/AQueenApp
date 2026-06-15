namespace C09_StagedDeploy;

public sealed class DeploymentFailedException : Exception
{
    public DeploymentFailedException(string message) : base(message)
    {
    }
}

public sealed class Deployer
{
    private readonly Cluster _cluster;

    public Deployer(Cluster cluster) => _cluster = cluster;

    // A rolling deploy is all-or-nothing: deploy the new version to each node in
    // turn and health-check it. The current implementation has NO compensation --
    // if a node fails its health check, the already-upgraded nodes are left on
    // the new version instead of being rolled back to the previous one.
    public void Roll(IReadOnlyList<string> nodes, string fromVersion, string toVersion)
    {
        foreach (var node in nodes)
        {
            _cluster.Deploy(node, toVersion);
            if (!_cluster.HealthCheck(node))
            {
                throw new DeploymentFailedException($"Node '{node}' failed its health check on {toVersion}.");
            }
        }
    }
}

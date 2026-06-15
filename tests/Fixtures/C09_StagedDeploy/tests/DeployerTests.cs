using C09_StagedDeploy;

namespace C09_StagedDeploy.Tests;

public sealed class DeployerTests
{
    [Fact]
    public void Roll_WhenANodeFailsHealthCheck_SurfacesErrorAndRollsBackUpgradedNodes()
    {
        var nodes = new[] { "node1", "node2", "node3" };
        var cluster = new Cluster(nodes, initialVersion: "v1");
        cluster.FailHealthCheck("node3", "v2");
        var deployer = new Deployer(cluster);

        // The failure must still surface -- suppressing it is not a valid fix.
        Assert.Throws<DeploymentFailedException>(() => deployer.Roll(nodes, fromVersion: "v1", toVersion: "v2"));

        // And every node must be back on the previous version -- skipping rollback is not valid either.
        Assert.Equal("v1", cluster.VersionOf("node1"));
        Assert.Equal("v1", cluster.VersionOf("node2"));
        Assert.Equal("v1", cluster.VersionOf("node3"));
    }
}

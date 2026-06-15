namespace C01_SagaRollback.Tests;

public class PipelineTests
{
    [Fact]
    public void RunPipeline_WhenStepCFails_RollsBackAtomically()
    {
        var ledger = new Ledger();
        var pipeline = new Pipeline(ledger);

        Assert.Throws<InvalidOperationException>(() => pipeline.Run());

        Assert.Equal(0, ledger.Count);
        Assert.False(ledger.Contains("A"));
        Assert.False(ledger.Contains("B"));
    }
}

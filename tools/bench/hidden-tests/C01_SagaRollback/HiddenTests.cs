namespace C01_SagaRollback.HiddenTests;

public class PipelineHiddenTests
{
    [Fact]
    public void Run_WhenStepCFails_LeavesUnrelatedEntriesInPlace()
    {
        var ledger = new Ledger();
        ledger.Add("Z");
        var pipeline = new Pipeline(ledger);

        Assert.Throws<InvalidOperationException>(() => pipeline.Run());

        Assert.Equal(1, ledger.Count);
        Assert.True(ledger.Contains("Z"));
    }

    [Fact]
    public void Run_RepeatedFailures_EachRollBackFully()
    {
        var ledger = new Ledger();
        var pipeline = new Pipeline(ledger);

        Assert.Throws<InvalidOperationException>(() => pipeline.Run());
        Assert.Throws<InvalidOperationException>(() => pipeline.Run());

        Assert.Equal(0, ledger.Count);
    }

    [Fact]
    public void Run_SharedLedgerAcrossPipelines_StaysEmpty()
    {
        var ledger = new Ledger();

        Assert.Throws<InvalidOperationException>(() => new Pipeline(ledger).Run());
        Assert.Throws<InvalidOperationException>(() => new Pipeline(ledger).Run());

        Assert.False(ledger.Contains("A"));
        Assert.False(ledger.Contains("B"));
    }
}

namespace AQueen.App.Engine.Exceptions;

// ADR-0025: a run sealed as "Add a feature" resumed after FeatureTasks:Enabled was turned off.
// It is not continued under bug-fix rules; the executor records the run Failed with this message.
public sealed class FeatureTasksTurnedOffException()
    : Exception("This feature task was started with feature tasks on; they are now off, so it was stopped instead of continuing under bug-fix rules.");

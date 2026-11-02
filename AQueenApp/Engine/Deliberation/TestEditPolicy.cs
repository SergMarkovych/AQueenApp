namespace AQueen.App.Engine.Deliberation;

// How a contract treats test files. Frozen: no test file may be written. AddOnly (ADR-0022 §8):
// the goal's wording asks for a test, so new files under tests/ may be added and the files there
// at run start stay frozen by path. AddOnlyInTestRoots (ADR-0025 AD-1): an "Add a feature" run
// with FeatureTasks:Enabled on; new files may be added inside the test roots project discovery
// finds, the files there at run start are frozen by content hash, and build configuration is
// frozen anywhere in the tree. Chosen by ITestEditPolicy, never by the goal's wording.
public enum TestEditPolicy
{
    Frozen,
    AddOnly,
    AddOnlyInTestRoots,
}

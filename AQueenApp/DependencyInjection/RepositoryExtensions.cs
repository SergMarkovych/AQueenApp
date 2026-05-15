namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // EF-backed repositories land in Phase E, when the run index moves from the
    // in-memory IRunIndex to an EF-backed one. Empty at Phase D.
    public static void AddRepositories(this IServiceCollection services)
    {
        _ = services;
    }
}

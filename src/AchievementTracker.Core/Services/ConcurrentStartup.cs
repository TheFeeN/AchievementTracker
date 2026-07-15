namespace AchievementTracker.Core.Services;

/// <summary>
/// Starts independent platform initializers in the supplied order before
/// awaiting any of them, so each can publish its cached state immediately.
/// </summary>
public static class ConcurrentStartup
{
    public static Task RunAsync(params Func<Task>[] initializers)
    {
        ArgumentNullException.ThrowIfNull(initializers);

        var tasks = new Task[initializers.Length];
        for (var i = 0; i < initializers.Length; i++)
        {
            var initialize = initializers[i]
                ?? throw new ArgumentException("A startup initializer cannot be null.", nameof(initializers));
            try
            {
                tasks[i] = initialize();
            }
            catch (Exception ex)
            {
                // Keep starting independent platforms, then surface the fault
                // through the combined task after every initializer was invoked.
                tasks[i] = Task.FromException(ex);
            }
        }

        return Task.WhenAll(tasks);
    }
}

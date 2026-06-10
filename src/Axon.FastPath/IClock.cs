namespace Axon.FastPath;

/// <summary>
/// Clock seam so time/date intents can be answered from an injected <see cref="DateTime"/>
/// source — production uses <see cref="SystemClock"/>, tests inject a fixed time.
/// </summary>
public interface IClock
{
    /// <summary>Returns the current local date and time.</summary>
    DateTime Now { get; }
}

/// <summary>Production clock: delegates to <see cref="DateTime.Now"/>.</summary>
public sealed class SystemClock : IClock
{
    /// <summary>Singleton instance.</summary>
    public static readonly SystemClock Instance = new();
    private SystemClock() { }
    public DateTime Now => DateTime.Now;
}

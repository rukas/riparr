using Microsoft.Extensions.Options;

namespace Riparr.Tests;

/// <summary>Minimal <see cref="IOptionsMonitor{T}"/> over a fixed value for service constructors in tests.</summary>
internal sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue { get; } = value;
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

internal static class TestOptionsMonitor
{
    public static IOptionsMonitor<T> Of<T>(T value) => new TestOptionsMonitor<T>(value);
}

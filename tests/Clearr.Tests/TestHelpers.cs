// Small test doubles shared by the test harness, the safety tests and mutation testing.
using Clearr.Core;

namespace Clearr.Tests;

internal class FakeDeleter : IDirectDeleter
{
    public List<string> Deleted { get; } = new();

    public long Measure(DirectTarget t) => 123;

    public string Delete(DirectTarget t)
    {
        Deleted.Add($"{t.Kind}:{t.ItemId}");
        return "deleted through Jellyfin";
    }
}

internal class SimpleFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new HttpClientHandler { UseProxy = false });
}

/// <summary>Collects log lines (with their level) so tests can check what gets logged.</summary>
internal sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
{
    public List<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Lines)
        {
            Lines.Add(logLevel + "|" + formatter(state, exception));
        }
    }
}

/// <summary>A typed <see cref="CapturingLogger"/>, for classes that take an ILogger&lt;T&gt;.</summary>
internal sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    private readonly CapturingLogger _inner = new();

    public List<string> Lines => _inner.Lines;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _inner.Log(logLevel, eventId, state, exception, formatter);
}

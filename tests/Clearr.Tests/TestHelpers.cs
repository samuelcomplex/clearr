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

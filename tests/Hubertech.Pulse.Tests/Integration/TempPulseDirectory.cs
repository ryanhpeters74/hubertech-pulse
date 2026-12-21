using System.Net;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Hubertech.Pulse.Tests.Integration;

/// <summary>
/// A throwaway directory holding one SQLite file (plus its <c>-wal</c>/<c>-shm</c> sidecars and <c>backups/</c>) and an
/// optional web root. Any number of hosts can be started against it in turn; disposing deletes everything.
/// </summary>
public sealed class TempPulseDirectory : IDisposable
{
    public TempPulseDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "hubertech-pulse-integration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string DatabasePath => Path.Combine(Root, "hubertech_pulse.db");

    public string ConnectionString => $"Data Source={DatabasePath};Pooling=False";

    public IEnumerable<string> SqliteFiles => [DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm"];

    /// <summary>Creates <c>wwwroot/index.html</c> (a stand-in for the Angular build) and returns the web root.</summary>
    public string CreateWebRoot(string indexHtml)
    {
        var webRoot = Path.Combine(Root, "wwwroot");
        Directory.CreateDirectory(webRoot);
        File.WriteAllText(Path.Combine(webRoot, "index.html"), indexHtml);
        return webRoot;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(100); // Windows can hold a just-closed SQLite handle for a moment.
            }
        }
    }
}

/// <summary>Records every request sent through any <see cref="IHttpClientFactory"/> client and every DNS lookup.</summary>
public sealed class OutboundRecorder
{
    private readonly List<string> _requests = [];
    private readonly HashSet<string> _allowed = new(StringComparer.Ordinal);
    private int _dnsLookups;

    public IReadOnlyList<string> Requests
    {
        get { lock (_requests) return _requests.ToList(); }
    }

    public int DnsLookups => Volatile.Read(ref _dnsLookups);

    /// <summary>Lets a request to this exact URL continue to the client's primary (fake) handler; all others fail.</summary>
    public OutboundRecorder Allow(string url)
    {
        _allowed.Add(new Uri(url).AbsoluteUri);
        return this;
    }

    /// <summary>Installs the recorder in front of every client and replaces DNS with a public-address stub.</summary>
    public void Install(IServiceCollection services)
    {
        services.ConfigureAll<HttpClientFactoryOptions>(o =>
            o.HttpMessageHandlerBuilderActions.Add(b => b.AdditionalHandlers.Insert(0, new Gate(this))));
        services.AddSingleton(new SafeUrlValidator((host, _) =>
        {
            Interlocked.Increment(ref _dnsLookups);
            return Task.FromResult(host.EndsWith(".private.test", StringComparison.OrdinalIgnoreCase)
                ? new[] { IPAddress.Parse("10.0.0.7") }
                : new[] { IPAddress.Parse("93.184.215.14") });
        }));
    }

    private sealed class Gate(OutboundRecorder owner) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (owner._requests) owner._requests.Add(url);
            return owner._allowed.Contains(url)
                ? base.SendAsync(request, cancellationToken)
                : throw new HttpRequestException($"Test host blocked an unexpected outbound request to {url}.");
        }
    }
}

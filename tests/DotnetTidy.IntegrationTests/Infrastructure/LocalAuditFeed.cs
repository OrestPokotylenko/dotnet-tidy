using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace DotnetTidy.IntegrationTests.Infrastructure;

internal sealed class LocalAuditFeed : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serveTask;

    public LocalAuditFeed(bool provideVulnerabilityData = true)
    {
        _listener.Start();
        string root = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
        ServiceIndexUrl = root + "index.json";
        _responses = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/index.json"] = provideVulnerabilityData
                ? "{\"version\":\"3.0.0\",\"resources\":[{\"@id\":\"" + root + "vulnerability.json\",\"@type\":\"VulnerabilityInfo/6.7.0\"}]}"
                : "{\"version\":\"3.0.0\",\"resources\":[]}",
            ["/vulnerability.json"] = "[{\"@name\":\"base\",\"@id\":\"" + root + "base.json\",\"@updated\":\"2025-01-01T00:00:00Z\"}]",
            ["/base.json"] = "{\"dotnettidy.audit.vulnerable\":[{\"url\":\"https://example.test/advisory/1\",\"severity\":2,\"versions\":\"[1.0.0,2.0.0)\"}]}",
        };
        _serveTask = ServeAsync();
    }

    private readonly Dictionary<string, string> _responses;
    public string ServiceIndexUrl
    {
        get;
    }
    public const string PackageId = "DotnetTidy.Audit.Vulnerable";

    public void AddTo(TemporaryDotnetWorkspace workspace)
    {
        XDocument config = XDocument.Load(workspace.NuGetConfigPath);
        config.Root!.Add(new XElement("auditSources", new XElement("clear"),
            new XElement("add", new XAttribute("key", "local-audit"),
                new XAttribute("value", ServiceIndexUrl),
                new XAttribute("allowInsecureConnections", "true"))));
        config.Save(workspace.NuGetConfigPath);
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            using (client)
            {
                NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string request = await reader.ReadLineAsync(_stop.Token) ?? "";
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token)))
                {
                }

                string path = request.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .ElementAtOrDefault(1) ?? "";
                bool found = _responses.TryGetValue(path, out string? content);
                byte[] body = Encoding.UTF8.GetBytes(content ?? "{}");
                byte[] header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {(found ? "200 OK" : "404 Not Found")}\r\n" +
                    $"Content-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, _stop.Token);
                await stream.WriteAsync(body, _stop.Token);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _serveTask.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}

using System.Net;
using System.Text;

namespace Scraper.UnitTests.Ai;

/// <summary>A fake HTTP server: records each request (with its body) and answers with canned JSON.</summary>
public sealed class RecordingHandler(Func<HttpRequestMessage, string, string> respond, IReadOnlyDictionary<string, string>? headers = null) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(respond(request, body), Encoding.UTF8, "application/json"),
        };
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            response.Headers.Add(name, value);
        }

        return response;
    }
}

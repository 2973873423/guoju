using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Guoju;

public partial class MainWindow
{
    sealed class TestServer(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(reply(request));
    }

    async Task CheckResume()
    {
        Directory.CreateDirectory(Output);
        foreach (string mode in new[] { "resume", "changed", "bad-range", "bad-tag", "expired", "weak" })
        {
            Uri uri = new($"https://example.invalid/{Guid.NewGuid()}");
            string tmp = Path.Combine(Output, Path.GetRandomFileName());
            int calls = 0;
            using var client = new HttpClient(new TestServer(request =>
            {
                bool resume = ++calls == 2 && mode != "weak";
                if (request.Headers.Range?.ToString() != (resume ? "bytes=3-" : null) ||
                    request.Headers.IfRange?.ToString() != (resume ? "\"v1\"" : null))
                    throw new InvalidDataException(mode + " 续传请求头异常");
                var response = new HttpResponseMessage();
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"", mode == "weak");
                if (calls == 1)
                {
                    response.Content = new ByteArrayContent("abc"u8.ToArray());
                    response.Content.Headers.ContentLength = 6;
                }
                else if (resume && mode == "expired") response.StatusCode = HttpStatusCode.RequestedRangeNotSatisfiable;
                else if (resume && mode != "changed")
                {
                    response.StatusCode = HttpStatusCode.PartialContent;
                    response.Content = new ByteArrayContent("def"u8.ToArray());
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(mode == "bad-range" ? 2 : 3, 5, 6);
                    if (mode == "bad-tag") response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
                }
                else
                {
                    response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
                    response.Content = new ByteArrayContent("newfile"u8.ToArray());
                }
                return response;
            }));
            try
            {
                try { await Receive(client, uri, tmp, default); throw new InvalidDataException("截断未识别"); }
                catch (HttpRequestException) { }
                await Receive(client, uri, tmp, default);
                if (File.ReadAllText(tmp) != (mode == "resume" ? "abcdef" : "newfile"))
                    throw new InvalidDataException(mode + " 续传内容错误");
            }
            finally { File.Delete(tmp); }
        }
    }
}

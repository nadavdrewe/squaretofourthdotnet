using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Services.SalesApi;
using NUnit.Framework;
using Shouldly;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class FourthPosGatewayClientTests
    {
        private const string Csv = "\"Site\",\"Amount\"\r\n\"004\",\"12.50\"\r\n";
        private string _path;

        [SetUp]
        public void WriteFixture()
        {
            _path = Path.Combine(Path.GetTempPath(), $"pos-contract-{Guid.NewGuid():N}.csv");
            File.WriteAllText(_path, Csv, new UTF8Encoding(false));
        }

        [TearDown]
        public void RemoveFixture() => File.Delete(_path);

        [Test]
        public async Task SendsPasswordGrantThenBearerMultipart_AndConfirmsFileReceipt()
        {
            var name = Path.GetFileName(_path);
            using var handler = new Stub(async (request, sequence) =>
            {
                request.Method.ShouldBe(HttpMethod.Post);
                request.RequestUri.Host.ShouldBe("fourth.example");
                if (sequence == 1)
                {
                    request.RequestUri.AbsolutePath.ShouldBe("/token");
                    request.Headers.Authorization.ShouldBeNull();
                    request.Content.Headers.ContentType.MediaType.ShouldBe("application/x-www-form-urlencoded");
                    var form = await request.Content.ReadAsStringAsync();
                    var fields = System.Web.HttpUtility.ParseQueryString(form);
                    fields.Count.ShouldBe(3);
                    fields["username"].ShouldBe("test+user");
                    fields["password"].ShouldBe("a&b");
                    fields["grant_type"].ShouldBe("password");
                    return Reply(HttpStatusCode.OK, "{\"access_token\":\"test-token\"}");
                }
                request.RequestUri.AbsolutePath.ShouldBe("/api/files");
                request.Headers.Authorization.Scheme.ShouldBe("Bearer");
                request.Headers.Authorization.Parameter.ShouldBe("test-token");
                var multipart = request.Content.ShouldBeOfType<MultipartFormDataContent>();
                multipart.Headers.ContentDisposition.FileName.Trim('"').ShouldBe(name);
                multipart.Headers.ContentType.MediaType.ShouldBe("multipart/form-data");
                var part = System.Linq.Enumerable.Single(multipart);
                part.Headers.ContentDisposition.FileName.Trim('"').ShouldBe(name);
                part.Headers.ContentType.MediaType.ShouldBe("text/csv");
                (await part.ReadAsByteArrayAsync()).ShouldBe(Encoding.UTF8.GetBytes(Csv));
                return Reply(HttpStatusCode.OK, $"[{{\"Name\":\"tenant/{name}\",\"Size\":{Encoding.UTF8.GetByteCount(Csv)}}}]");
            });
            using var http = new HttpClient(handler);
            var result = await new FourthPosGatewayClient("https://fourth.example", http)
                .UploadAsync("test+user", "a&b", _path);
            handler.Requests.ShouldBe(2);
            result.Outcome.ShouldBe(PosUploadOutcome.FileReceived);
            result.ReceiptSize.ShouldBe(Encoding.UTF8.GetByteCount(Csv));
        }

        [TestCase(200, "not JSON", PosUploadOutcome.Unknown)]
        [TestCase(200, "[{\"Name\":\"wrong.csv\",\"Size\":10}]", PosUploadOutcome.Unknown)]
        [TestCase(202, "[]", PosUploadOutcome.Unknown)]
        [TestCase(302, "", PosUploadOutcome.Unknown)]
        [TestCase(400, "", PosUploadOutcome.Rejected)]
        [TestCase(503, "", PosUploadOutcome.Unknown)]
        public async Task ClassifiesUploadWithoutRetry(int code, string body, PosUploadOutcome expected)
        {
            using var handler = new Stub((_, sequence) => Task.FromResult(sequence == 1
                ? Reply(HttpStatusCode.OK, "{\"access_token\":\"test-token\"}") : Reply((HttpStatusCode)code, body)));
            using var http = new HttpClient(handler);
            var result = await new FourthPosGatewayClient("https://fourth.example", http)
                .UploadAsync("user", "password", _path);
            handler.Requests.ShouldBe(2);
            result.Outcome.ShouldBe(expected);
        }

        [TestCase(400, "secret")]
        [TestCase(503, "secret")]
        [TestCase(200, "malformed")]
        [TestCase(200, "{\"access_token\":\"token with spaces\"}")]
        public async Task AuthenticationFailureNeverPostsAFile(int status, string body)
        {
            using var tokenFailure = new Stub((request, _) =>
            {
                request.RequestUri.AbsolutePath.ShouldBe("/token");
                return Task.FromResult(Reply((HttpStatusCode)status, body));
            });
            using var firstHttp = new HttpClient(tokenFailure);
            var result = await new FourthPosGatewayClient("https://fourth.example", firstHttp).UploadAsync("user", "password", _path);
            result.Outcome.ShouldBe(PosUploadOutcome.AuthenticationFailed);
            result.StatusCode.ShouldBe(status);
            tokenFailure.Requests.ShouldBe(1);
        }

        [Test]
        public async Task DistinguishesTokenTransportFailureFromAnUnknownUpload()
        {
            using var tokenFailure = new Stub((_, _) => throw new HttpRequestException());
            using var firstHttp = new HttpClient(tokenFailure);
            var failed = await new FourthPosGatewayClient("https://fourth.example", firstHttp).UploadAsync("user", "password", _path);
            failed.Outcome.ShouldBe(PosUploadOutcome.AuthenticationFailed);
            failed.StatusCode.ShouldBeNull();
            tokenFailure.Requests.ShouldBe(1);
            using var disconnected = new Stub((_, sequence) => sequence == 1
                ? Task.FromResult(Reply(HttpStatusCode.OK, "{\"access_token\":\"test-token\"}"))
                : throw new HttpRequestException());
            using var secondHttp = new HttpClient(disconnected);
            var result = await new FourthPosGatewayClient("https://fourth.example", secondHttp)
                .UploadAsync("user", "password", _path);
            result.Outcome.ShouldBe(PosUploadOutcome.Unknown);
            disconnected.Requests.ShouldBe(2);
        }

        [TestCase("http://fourth.example")]
        [TestCase("https://user@fourth.example")]
        [TestCase("https://fourth.example/other")]
        public void RejectsUnsafeOrAmbiguousOrigin(string url) =>
            Should.Throw<ArgumentException>(() => new FourthPosGatewayClient(url));

        private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        [Test]
        public async Task UsesExactPrefixedGatewayEndpointsWithoutDroppingPathOrTokenCasing()
        {
            using var handler = new Stub((request, sequence) =>
            {
                request.RequestUri.AbsolutePath.ShouldBe(sequence == 1 ? "/api/eposgateway/Token" : "/api/eposgateway/api/files");
                return Task.FromResult(sequence == 1 ? Reply(HttpStatusCode.OK, "{\"access_token\":\"test-token\"}") :
                    Reply(HttpStatusCode.Accepted, "[]"));
            });
            using var http = new HttpClient(handler);
            var client = FourthPosGatewayClient.ForEndpoints("https://fourth.example/api/eposgateway/Token",
                "https://fourth.example/api/eposgateway/api/files", http);
            client.Origin.ShouldBe("https://fourth.example/api/eposgateway");
            (await client.UploadAsync("test-user", "test-password", _path)).Outcome.ShouldBe(PosUploadOutcome.Unknown);
            handler.Requests.ShouldBe(2);
        }

        [TestCase("https://elsewhere.example/api/eposgateway/api/files")]
        [TestCase("https://fourth.example/different/api/files")]
        [TestCase("https://fourth.example/api/eposgateway/api/files?query=1")]
        [TestCase(null)]
        public void RejectsMismatchedOrIncompleteProvisionedEndpointPair(string filesUrl) =>
            Should.Throw<ArgumentException>(() => FourthPosGatewayClient.ForEndpoints(
                "https://fourth.example/api/eposgateway/Token", filesUrl));

        private sealed class Stub(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> reply) : HttpMessageHandler
        {
            public int Requests { get; private set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                reply(request, ++Requests);
        }
    }
}

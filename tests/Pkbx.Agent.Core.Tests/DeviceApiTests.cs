using System.Net;
using System.Text;
using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public class DeviceApiTests
{
    private static readonly Envelope Env = new("dev_1", """{"a":1}""", "sig");
    private static readonly DeviceCredential Cred = new("cred-text");

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            var response = await respond(request).WaitAsync(ct);
            return response;
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (DeviceApi Api, FakeHandler Handler) Api(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> respond, TimeSpan? timeout = null)
    {
        var handler = new FakeHandler(respond);
        return (new DeviceApi(new HttpClient(handler), new Uri("https://pkbx.test"), timeout), handler);
    }

    private static (DeviceApi Api, FakeHandler Handler) Api(HttpStatusCode status, string json) =>
        Api(_ => Task.FromResult(Json(status, json)));

    [Fact]
    public async Task Poll_posts_the_envelope_with_the_device_credential()
    {
        var (api, handler) = Api(HttpStatusCode.OK,
            """{"result":{"v":1,"kid":"k1","payload":"{}","sig":"s"},"keysetEtag":"e1"}""");

        var result = await api.PollAsync(Cred, Env, TestContext.Current.CancellationToken);

        var ok = Assert.IsType<ApiResult<StateResponse>.Ok>(result);
        Assert.Equal("e1", ok.Value.KeysetEtag);
        var (request, body) = Assert.Single(handler.Seen);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://pkbx.test/api/v1/devices/poll", request.RequestUri!.ToString());
        Assert.Equal("Device cred-text", request.Headers.Authorization!.ToString());
        Assert.Equal("""{"v":1,"kid":"dev_1","payload":"{\"a\":1}","sig":"sig"}""", body);
    }

    [Fact]
    public async Task Each_endpoint_has_its_path_and_only_device_calls_carry_the_credential()
    {
        var (api, handler) = Api(_ => Task.FromResult(Json(HttpStatusCode.OK, "{}")));

        await api.PairAsync(new PairStartRequest("pk", "h", "windows", "0.1.0"), TestContext.Current.CancellationToken);
        await api.PairStatusAsync(Env, TestContext.Current.CancellationToken);
        await api.AckAsync(Cred, Env, TestContext.Current.CancellationToken);
        await api.ReportsAsync(Cred, [Env], TestContext.Current.CancellationToken);

        Assert.Equal(
            ["/api/v1/devices/pair", "/api/v1/devices/pair/status", "/api/v1/devices/ack", "/api/v1/devices/reports"],
            handler.Seen.Select(s => s.Request.RequestUri!.AbsolutePath));
        Assert.Equal([false, false, true, true], handler.Seen.Select(s => s.Request.Headers.Authorization is not null));
        Assert.Equal("""{"reports":[{"v":1,"kid":"dev_1","payload":"{\"a\":1}","sig":"sig"}]}""", handler.Seen[3].Body);
    }

    [Theory]
    [InlineData("revoked", DeviceAuthError.Revoked)]
    [InlineData("repair_required", DeviceAuthError.RepairRequired)]
    [InlineData("unauthorized", DeviceAuthError.Unauthorized)]
    [InlineData("something_new", DeviceAuthError.Unauthorized)]
    public async Task A_401_is_an_auth_refusal_with_its_code(string error, DeviceAuthError expected)
    {
        var (api, _) = Api(HttpStatusCode.Unauthorized, $$"""{"error":"{{error}}"}""");
        var auth = Assert.IsType<ApiResult<StateResponse>.Auth>(await api.PollAsync(Cred, Env, TestContext.Current.CancellationToken));
        Assert.Equal(expected, auth.Error);
    }

    [Fact]
    public async Task A_409_stale_seq_is_its_own_answer()
    {
        var (api, _) = Api(HttpStatusCode.Conflict, """{"error":"stale_seq"}""");
        Assert.IsType<ApiResult<OkResponse>.StaleSeq>(await api.AckAsync(Cred, Env, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_429_carries_retry_after()
    {
        var (api, _) = Api(_ =>
        {
            var r = Json(HttpStatusCode.TooManyRequests, """{"error":"rate_limited"}""");
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(r);
        });
        var limited = Assert.IsType<ApiResult<PairStartResponse>.RateLimited>(
            await api.PairAsync(new PairStartRequest("pk", "h", "windows", "0.1.0"), TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(30), limited.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"malformed"}""", 400, "malformed")]
    [InlineData(HttpStatusCode.InternalServerError, "oops", 500, null)]
    [InlineData(HttpStatusCode.OK, """{"result":42}""", 200, "malformed_response")]
    public async Task Other_answers_are_failures(HttpStatusCode status, string body, int code, string? error)
    {
        var (api, _) = Api(status, body);
        var failed = Assert.IsType<ApiResult<StateResponse>.Failed>(await api.PollAsync(Cred, Env, TestContext.Current.CancellationToken));
        Assert.Equal((code, error), (failed.Status, failed.Error));
    }

    [Fact]
    public async Task No_network_is_a_failure_not_an_exception()
    {
        var (api, _) = Api(_ => throw new HttpRequestException("no route"));
        var failed = Assert.IsType<ApiResult<StateResponse>.Failed>(await api.PollAsync(Cred, Env, TestContext.Current.CancellationToken));
        Assert.Equal((0, "network"), (failed.Status, failed.Error));
    }

    [Fact]
    public async Task A_request_that_hangs_times_out()
    {
        var (api, _) = Api(_ => new TaskCompletionSource<HttpResponseMessage>().Task, TimeSpan.FromMilliseconds(50));
        var failed = Assert.IsType<ApiResult<StateResponse>.Failed>(await api.PollAsync(Cred, Env, TestContext.Current.CancellationToken));
        Assert.Equal((0, "timeout"), (failed.Status, failed.Error));
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_swallowed()
    {
        var (api, _) = Api(_ => new TaskCompletionSource<HttpResponseMessage>().Task);
        using var cts = new CancellationTokenSource();
        var task = api.PollAsync(Cred, Env, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public void The_default_timeout_is_8_seconds() => Assert.Equal(TimeSpan.FromSeconds(8), DeviceApi.DefaultTimeout);
}

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>The answer of a device API call. Never an exception for an HTTP or network failure.</summary>
public abstract record ApiResult<T>
{
    private ApiResult() { }

    public sealed record Ok(T Value) : ApiResult<T>;

    /// <summary>401: <c>unauthorized</c>, <c>revoked</c> or <c>repair_required</c>.</summary>
    public sealed record Auth(DeviceAuthError Error) : ApiResult<T>;

    /// <summary>409 <c>stale_seq</c>: the <c>seq</c> was not above the last one the server accepted.</summary>
    public sealed record StaleSeq : ApiResult<T>;

    /// <summary>429 (pairing start past its limit).</summary>
    public sealed record RateLimited(TimeSpan? RetryAfter) : ApiResult<T>;

    /// <summary>Anything else. <see cref="Status"/> 0 means no HTTP answer (<c>network</c> or <c>timeout</c>).</summary>
    public sealed record Failed(int Status, string? Error) : ApiResult<T>;
}

/// <summary>The HTTP side of the device API (protocol §2, §7).</summary>
public interface IDeviceApi
{
    Task<ApiResult<PairStartResponse>> PairAsync(PairStartRequest request, CancellationToken ct);
    Task<ApiResult<PairStatusResponse>> PairStatusAsync(Envelope pairStatus, CancellationToken ct);
    Task<ApiResult<StateResponse>> PollAsync(DeviceCredential credential, Envelope poll, CancellationToken ct);
    Task<ApiResult<OkResponse>> AckAsync(DeviceCredential credential, Envelope ack, CancellationToken ct);
    Task<ApiResult<ReportsResponse>> ReportsAsync(DeviceCredential credential, IReadOnlyList<Envelope> reports, CancellationToken ct);
}

public sealed class DeviceApi(HttpClient http, Uri baseUrl, TimeSpan? timeout = null) : IDeviceApi
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public Task<ApiResult<PairStartResponse>> PairAsync(PairStartRequest request, CancellationToken ct) =>
        PostAsync<PairStartRequest, PairStartResponse>("/api/v1/devices/pair", request, null, ct);

    public Task<ApiResult<PairStatusResponse>> PairStatusAsync(Envelope pairStatus, CancellationToken ct) =>
        PostAsync<EnvelopeDto, PairStatusResponse>("/api/v1/devices/pair/status", EnvelopeDto.From(pairStatus), null, ct);

    public Task<ApiResult<StateResponse>> PollAsync(DeviceCredential credential, Envelope poll, CancellationToken ct) =>
        PostAsync<EnvelopeDto, StateResponse>("/api/v1/devices/poll", EnvelopeDto.From(poll), credential, ct);

    public Task<ApiResult<OkResponse>> AckAsync(DeviceCredential credential, Envelope ack, CancellationToken ct) =>
        PostAsync<EnvelopeDto, OkResponse>("/api/v1/devices/ack", EnvelopeDto.From(ack), credential, ct);

    public Task<ApiResult<ReportsResponse>> ReportsAsync(
        DeviceCredential credential, IReadOnlyList<Envelope> reports, CancellationToken ct) =>
        PostAsync<ReportsRequest, ReportsResponse>("/api/v1/devices/reports",
            new ReportsRequest([.. reports.Select(EnvelopeDto.From)]), credential, ct);

    private async Task<ApiResult<TRes>> PostAsync<TReq, TRes>(
        string path, TReq body, DeviceCredential? credential, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUrl, path))
        {
            Content = new StringContent(DeviceJson.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (credential is { } c) request.Headers.Authorization = new AuthenticationHeaderValue("Device", c.Value);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);

        HttpResponseMessage response;
        string text;
        try
        {
            response = await http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            text = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ApiResult<TRes>.Failed(0, "timeout");
        }
        catch (HttpRequestException)
        {
            return new ApiResult<TRes>.Failed(0, "network");
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return new ApiResult<TRes>.Ok(DeviceJson.Deserialize<TRes>(text));
                }
                catch (JsonException)
                {
                    return new ApiResult<TRes>.Failed(status, "malformed_response");
                }
            }

            var error = ErrorCode(text);
            return response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new ApiResult<TRes>.Auth(Wire.AuthErrorOf(error)),
                HttpStatusCode.Conflict when error == "stale_seq" => new ApiResult<TRes>.StaleSeq(),
                HttpStatusCode.TooManyRequests => new ApiResult<TRes>.RateLimited(RetryAfter(response)),
                _ => new ApiResult<TRes>.Failed(status, error),
            };
        }
    }

    private static string? ErrorCode(string text)
    {
        try
        {
            return DeviceJson.Deserialize<ErrorResponse>(text).Error;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => null,
        };
}

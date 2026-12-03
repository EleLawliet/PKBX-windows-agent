using System.Collections.Concurrent;
using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests.Fakes;

/// <summary>An <see cref="IDeviceApi"/> whose answers the test scripts, recording every call.</summary>
public sealed class FakeDeviceApi : IDeviceApi
{
    public ConcurrentQueue<(string Call, object Body)> Calls { get; } = new();

    public Func<PairStartRequest, ApiResult<PairStartResponse>> OnPair { get; set; } =
        _ => new ApiResult<PairStartResponse>.Failed(0, "network");

    public Func<Envelope, ApiResult<PairStatusResponse>> OnPairStatus { get; set; } =
        _ => new ApiResult<PairStatusResponse>.Ok(new PairStatusResponse("pending", DateTimeOffset.UnixEpoch));

    public Func<Envelope, ApiResult<StateResponse>> OnPoll { get; set; } =
        _ => new ApiResult<StateResponse>.Failed(0, "network");

    public Func<Envelope, ApiResult<OkResponse>> OnAck { get; set; } =
        _ => new ApiResult<OkResponse>.Ok(new OkResponse(true));

    public Func<IReadOnlyList<Envelope>, ApiResult<ReportsResponse>> OnReports { get; set; } =
        r => new ApiResult<ReportsResponse>.Ok(new ReportsResponse(
            [.. r.Select(e => new ReportResultDto(DeviceJson.Deserialize<ReportPayload>(e.Payload).Seq, "accepted"))]));

    public IEnumerable<T> Bodies<T>(string call) => Calls.Where(c => c.Call == call).Select(c => (T)c.Body);

    public Task<ApiResult<PairStartResponse>> PairAsync(PairStartRequest request, CancellationToken ct) =>
        Answer("pair", request, () => OnPair(request));

    public Task<ApiResult<PairStatusResponse>> PairStatusAsync(Envelope pairStatus, CancellationToken ct) =>
        Answer("pair_status", pairStatus, () => OnPairStatus(pairStatus));

    public Task<ApiResult<StateResponse>> PollAsync(DeviceCredential credential, Envelope poll, CancellationToken ct) =>
        Answer("poll", poll, () => OnPoll(poll));

    public Task<ApiResult<OkResponse>> AckAsync(DeviceCredential credential, Envelope ack, CancellationToken ct) =>
        Answer("ack", ack, () => OnAck(ack));

    public Task<ApiResult<ReportsResponse>> ReportsAsync(
        DeviceCredential credential, IReadOnlyList<Envelope> reports, CancellationToken ct) =>
        Answer("reports", reports, () => OnReports(reports));

    private Task<T> Answer<T>(string call, object body, Func<T> answer)
    {
        Calls.Enqueue((call, body));
        return Task.FromResult(answer());
    }
}

/// <summary>An <see cref="IProtector"/> that changes nothing (the store's own tests cover protection).</summary>
public sealed class IdentityProtector : IProtector
{
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}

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

    public IEnumerable<T> Bodies<T>(string call) => Calls.Where(c => c.Call == call).Select(c => (T)c.Body);

    public Task<ApiResult<PairStartResponse>> PairAsync(PairStartRequest request, CancellationToken ct) =>
        Answer("pair", request, () => OnPair(request));

    public Task<ApiResult<PairStatusResponse>> PairStatusAsync(Envelope pairStatus, CancellationToken ct) =>
        Answer("pair_status", pairStatus, () => OnPairStatus(pairStatus));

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

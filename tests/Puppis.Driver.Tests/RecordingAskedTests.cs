using Puppis.Contracts;
using Puppis.Driver.Sessions;

namespace Puppis.Driver.Tests;

public sealed class RecordingAskedTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ARecordingCountsAsUnderWayOnItsOutputRootFromTheMomentItIsAskedFor()
    {
        await using MoveBench bench = await MoveBench.Start();
        var seen = new List<(string Root, bool Recording, int Sessions)>();

        bench.Sessions.RecordingAsked += root =>
            seen.Add((root, bench.Sessions.IsRecordingOn(root), bench.Sessions.Sessions.Count));

        Assert.False(bench.Sessions.IsRecordingOn("primary"));

        TunerSession recording = await bench.Recording("on-air", "primary", "k-1");

        Assert.Equal([("primary", true, 0)], seen);
        Assert.True(bench.Sessions.IsRecordingOn("primary"));
        Assert.False(bench.Sessions.IsRecordingOn(MoveBench.Shelf));

        MoveBench.End(recording);

        Assert.True(
            SpinWait.SpinUntil(() => !bench.Sessions.IsRecordingOn("primary"), Patience),
            "The recording ended and its output root still counts as recorded on."
        );
    }

    [Fact]
    public async Task ARecordingThatWasRefusedNoLongerCountsOnItsOutputRoot()
    {
        await using MoveBench bench = await MoveBench.Start();
        var asked = new List<string>();

        bench.Sessions.RecordingAsked += asked.Add;

        SessionStart refused = await bench.Sessions
            .BeginAsync(
                DriverUnderTest.Recording("on-air", bench.Clock.GetUtcNow().AddHours(1), MoveBench.Shelf, "k-1") with
                {
                    DeviceId = "no-such-tuner",
                }
            )
            .WaitAsync(Patience);

        Assert.NotEqual(SessionRefusal.None, refused.Refusal);
        Assert.Equal([MoveBench.Shelf], asked);
        Assert.False(bench.Sessions.IsRecordingOn(MoveBench.Shelf));
    }

    [Fact]
    public async Task ARecordingOnAnOutputRootNobodyDeclaredIsNotAnnounced()
    {
        await using MoveBench bench = await MoveBench.Start();
        var asked = new List<string>();

        bench.Sessions.RecordingAsked += asked.Add;

        SessionStart refused = await bench.Sessions
            .BeginAsync(DriverUnderTest.Recording("on-air", bench.Clock.GetUtcNow().AddHours(1), "nowhere", "k-1"))
            .WaitAsync(Patience);

        Assert.Equal(SessionRefusal.UnknownOutputRoot, refused.Refusal);
        Assert.Empty(asked);
    }

    [Fact]
    public async Task WatchingLiveIsNotARecordingOnAnyOutputRoot()
    {
        await using MoveBench bench = await MoveBench.Start();
        var asked = new List<string>();

        bench.Sessions.RecordingAsked += asked.Add;

        SessionStart live = await bench.Sessions.BeginAsync(DriverUnderTest.Live("watching")).WaitAsync(Patience);

        Assert.True(live.TryGetSession(out TunerSession? session), live.Detail);
        Assert.Empty(asked);
        Assert.False(bench.Sessions.IsRecordingOn("primary"));

        MoveBench.End(session);
    }
}

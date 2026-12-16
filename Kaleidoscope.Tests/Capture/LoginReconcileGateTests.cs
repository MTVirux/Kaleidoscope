using Kaleidoscope.Services.Resources.Capture;
using Xunit;

namespace Kaleidoscope.Tests.Capture;

public class LoginReconcileGateTests
{
    private const ulong Alice = 1001;
    private const ulong Bob = 2002;
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(2);

    private static LoginReconcileGate NewGate() => new(Settle, GiveUp);

    [Fact]
    public void ScansOnce_AfterBagsLoadAndSettle()
    {
        var gate = NewGate();

        Assert.False(gate.ShouldScan(T0, isLoggedIn: true, Alice, bagsLoaded: true));               // first seen loaded
        Assert.False(gate.ShouldScan(T0.AddSeconds(2), true, Alice, true));                          // still settling
        Assert.True(gate.ShouldScan(T0.AddSeconds(3), true, Alice, true));                           // settled
        Assert.False(gate.ShouldScan(T0.AddSeconds(4), true, Alice, true));                          // once per login
        Assert.False(gate.ShouldScan(T0.AddMinutes(30), true, Alice, true));
        Assert.Equal(Alice, gate.DoneForPid);
    }

    [Fact]
    public void WaitsWhileBagsAreNotLoaded()
    {
        var gate = NewGate();

        Assert.False(gate.ShouldScan(T0, true, Alice, bagsLoaded: false));
        Assert.False(gate.ShouldScan(T0.AddSeconds(10), true, Alice, bagsLoaded: false));
        Assert.False(gate.ShouldScan(T0.AddSeconds(11), true, Alice, bagsLoaded: true));             // settle starts now
        Assert.False(gate.ShouldScan(T0.AddSeconds(13), true, Alice, bagsLoaded: true));
        Assert.True(gate.ShouldScan(T0.AddSeconds(14), true, Alice, bagsLoaded: true));
    }

    [Fact]
    public void BagsUnloadingDuringSettle_RestartsTheSettleDelay()
    {
        var gate = NewGate();

        Assert.False(gate.ShouldScan(T0, true, Alice, true));
        Assert.False(gate.ShouldScan(T0.AddSeconds(2), true, Alice, false));                         // flickered
        Assert.False(gate.ShouldScan(T0.AddSeconds(4), true, Alice, true));                          // settle restarts here
        Assert.False(gate.ShouldScan(T0.AddSeconds(6), true, Alice, true));
        Assert.True(gate.ShouldScan(T0.AddSeconds(7), true, Alice, true));
    }

    [Fact]
    public void NotLoggedInOrNoContentId_NeverScans()
    {
        var gate = NewGate();

        Assert.False(gate.ShouldScan(T0, isLoggedIn: false, Alice, bagsLoaded: true));
        Assert.False(gate.ShouldScan(T0.AddMinutes(1), isLoggedIn: false, Alice, bagsLoaded: true));
        Assert.False(gate.ShouldScan(T0, isLoggedIn: true, playerContentId: 0, bagsLoaded: true));
        Assert.False(gate.ShouldScan(T0.AddMinutes(1), isLoggedIn: true, playerContentId: 0, bagsLoaded: true));
    }

    [Fact]
    public void LoggingOutAndBackIn_ScansAgainForTheSameCharacter()
    {
        var gate = NewGate();
        Assert.False(gate.ShouldScan(T0, true, Alice, true));
        Assert.True(gate.ShouldScan(T0.AddSeconds(3), true, Alice, true));

        Assert.False(gate.ShouldScan(T0.AddMinutes(10), isLoggedIn: false, 0, bagsLoaded: false));
        Assert.Equal(0UL, gate.DoneForPid);

        var relog = T0.AddMinutes(11);
        Assert.False(gate.ShouldScan(relog, true, Alice, true));
        Assert.True(gate.ShouldScan(relog.AddSeconds(3), true, Alice, true));
    }

    [Fact]
    public void CharacterSwitch_ScansTheNewCharacter()
    {
        var gate = NewGate();
        Assert.False(gate.ShouldScan(T0, true, Alice, true));
        Assert.True(gate.ShouldScan(T0.AddSeconds(3), true, Alice, true));

        Assert.False(gate.ShouldScan(T0.AddMinutes(5), true, Bob, true));
        Assert.True(gate.ShouldScan(T0.AddMinutes(5).AddSeconds(3), true, Bob, true));
        Assert.Equal(Bob, gate.DoneForPid);
    }

    [Fact]
    public void ContentIdChangingMidSettle_RestartsForTheNewCharacter()
    {
        var gate = NewGate();
        Assert.False(gate.ShouldScan(T0, true, Alice, true));
        Assert.False(gate.ShouldScan(T0.AddSeconds(2), true, Bob, true));                            // Bob's settle starts here
        Assert.False(gate.ShouldScan(T0.AddSeconds(4), true, Bob, true));
        Assert.True(gate.ShouldScan(T0.AddSeconds(5), true, Bob, true));
        Assert.Equal(Bob, gate.DoneForPid);
    }

    [Fact]
    public void BagsNeverLoading_GivesUpForThatLogin()
    {
        var gate = NewGate();
        Assert.False(gate.ShouldScan(T0, true, Alice, false));
        Assert.False(gate.ShouldScan(T0 + GiveUp, true, Alice, false));                              // gives up
        Assert.Equal(Alice, gate.DoneForPid);

        // Even if the bags show up later in the same login, the abandoned scan doesn't fire.
        Assert.False(gate.ShouldScan(T0 + GiveUp + TimeSpan.FromSeconds(1), true, Alice, true));
        Assert.False(gate.ShouldScan(T0 + GiveUp + TimeSpan.FromSeconds(10), true, Alice, true));
    }

    [Fact]
    public void DefaultTimings_AreSane()
    {
        Assert.True(LoginReconcileGate.DefaultSettleDelay > TimeSpan.Zero);
        Assert.True(LoginReconcileGate.DefaultGiveUpAfter > LoginReconcileGate.DefaultSettleDelay);
    }
}

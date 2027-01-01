using LoopDPI.Core;
using Xunit;

namespace LoopDPI.Core.Tests;

public class Ps4ConsoleSelectionTests
{
    [Fact]
    public void Resolve_RecognizingPs4_AutoSelectsTrue()
    {
        var state = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.15",
            DetectedConsoleKind.Ps4);

        Assert.True(state.IsPs4Selected);
        Assert.True(state.IsAutoSelected);
        Assert.Equal("10.0.0.15", state.TargetIp);
        Assert.Equal(DetectedConsoleKind.Ps4, state.TargetKind);
        Assert.Null(state.ManualOverrideIp);
        Assert.Null(state.ManualOverrideValue);
    }

    [Fact]
    public void Resolve_SamePs4AfterManualUncheck_PreservesFalseAcrossReDetectionAndTransientUnknown()
    {
        var detected = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.15",
            DetectedConsoleKind.Ps4);
        var uncheckedByUser = Ps4ConsoleSelection.RecordManualToggle(
            detected,
            "10.0.0.15",
            isChecked: false);

        // Background re-detection with whitespace difference must not fight the user.
        var redetected = Ps4ConsoleSelection.Resolve(
            uncheckedByUser,
            "  10.0.0.15  ",
            DetectedConsoleKind.Ps4);

        Assert.False(redetected.IsPs4Selected);
        Assert.False(redetected.IsAutoSelected);
        Assert.Equal("10.0.0.15", redetected.ManualOverrideIp);
        Assert.False(redetected.ManualOverrideValue);
        Assert.Equal(DetectedConsoleKind.Ps4, redetected.ManualOverrideKind);

        // Transient offline/unknown poll must keep the override intact.
        var transientUnknown = Ps4ConsoleSelection.Resolve(
            redetected,
            "10.0.0.15",
            DetectedConsoleKind.Unknown);

        Assert.False(transientUnknown.IsPs4Selected);
        Assert.Equal("10.0.0.15", transientUnknown.ManualOverrideIp);
        Assert.False(transientUnknown.ManualOverrideValue);

        var redetectedAfterUnknown = Ps4ConsoleSelection.Resolve(
            transientUnknown,
            "10.0.0.15",
            DetectedConsoleKind.Ps4);

        Assert.False(redetectedAfterUnknown.IsPs4Selected);
        Assert.False(redetectedAfterUnknown.IsAutoSelected);
    }

    [Fact]
    public void Resolve_SwitchingToDifferentPs4IpAfterManualUncheck_ReEnablesAutoSelect()
    {
        var detectedA = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.15",
            DetectedConsoleKind.Ps4);
        var uncheckedA = Ps4ConsoleSelection.RecordManualToggle(
            detectedA,
            "10.0.0.15",
            isChecked: false);

        var detectedB = Ps4ConsoleSelection.Resolve(
            uncheckedA,
            "10.0.0.22",
            DetectedConsoleKind.Ps4);

        Assert.True(detectedB.IsPs4Selected);
        Assert.True(detectedB.IsAutoSelected);
        Assert.Equal("10.0.0.22", detectedB.TargetIp);
        Assert.Equal(DetectedConsoleKind.Ps4, detectedB.TargetKind);
        Assert.Null(detectedB.ManualOverrideIp);
        Assert.Null(detectedB.ManualOverrideValue);
    }

    [Fact]
    public void Resolve_SwitchingFromAutoSelectedPs4ToPs5DifferentIp_ClearsFlag()
    {
        var ps4 = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.15",
            DetectedConsoleKind.Ps4);

        var ps5 = Ps4ConsoleSelection.Resolve(
            ps4,
            "10.0.0.30",
            DetectedConsoleKind.Ps5);

        Assert.False(ps5.IsPs4Selected);
        Assert.False(ps5.IsAutoSelected);
        Assert.Equal("10.0.0.30", ps5.TargetIp);
        Assert.Equal(DetectedConsoleKind.Ps5, ps5.TargetKind);
        Assert.Null(ps5.ManualOverrideIp);
    }

    [Fact]
    public void Resolve_SwitchingFromAutoSelectedPs4ToPs5SameStaticIp_ClearsFlag()
    {
        var ps4 = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "192.168.10.2",
            DetectedConsoleKind.Ps4);

        var ps5 = Ps4ConsoleSelection.Resolve(
            ps4,
            "192.168.10.2",
            DetectedConsoleKind.Ps5);

        Assert.False(ps5.IsPs4Selected);
        Assert.False(ps5.IsAutoSelected);
        Assert.Equal("192.168.10.2", ps5.TargetIp);
        Assert.Equal(DetectedConsoleKind.Ps5, ps5.TargetKind);
    }

    [Fact]
    public void Resolve_ExplicitManualOptInOnPs5_PreservedOnSubsequentPs5Polls()
    {
        var ps5 = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.30",
            DetectedConsoleKind.Ps5);
        var manualOn = Ps4ConsoleSelection.RecordManualToggle(
            ps5,
            "10.0.0.30",
            isChecked: true);

        var repolled = Ps4ConsoleSelection.Resolve(
            manualOn,
            "10.0.0.30",
            DetectedConsoleKind.Ps5);

        Assert.True(repolled.IsPs4Selected);
        Assert.False(repolled.IsAutoSelected);
        Assert.Equal("10.0.0.30", repolled.ManualOverrideIp);
        Assert.True(repolled.ManualOverrideValue);
        Assert.Equal(DetectedConsoleKind.Ps5, repolled.ManualOverrideKind);
    }

    [Fact]
    public void Resolve_ManualCheckOnPs4ThenSwitchToPs5DifferentIp_ClearsFlag()
    {
        var ps4 = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.15",
            DetectedConsoleKind.Ps4);
        var manualOnPs4 = Ps4ConsoleSelection.RecordManualToggle(
            ps4,
            "10.0.0.15",
            isChecked: true);

        var ps5 = Ps4ConsoleSelection.Resolve(
            manualOnPs4,
            "10.0.0.30",
            DetectedConsoleKind.Ps5);

        Assert.False(ps5.IsPs4Selected);
        Assert.False(ps5.IsAutoSelected);
        Assert.Equal("10.0.0.30", ps5.TargetIp);
        Assert.Equal(DetectedConsoleKind.Ps5, ps5.TargetKind);
        Assert.Null(ps5.ManualOverrideIp);
    }

    [Fact]
    public void Resolve_UnknownState_PreservesCurrentSettingAndAllowsLaterPs5Clear()
    {
        // Initial false preserved on unknown and empty IP.
        var stillFalse = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.99",
            DetectedConsoleKind.Unknown);
        Assert.False(stillFalse.IsPs4Selected);
        Assert.Equal("10.0.0.99", stillFalse.TargetIp);

        var emptyIp = Ps4ConsoleSelection.Resolve(
            stillFalse,
            "   ",
            DetectedConsoleKind.Ps4);
        Assert.False(emptyIp.IsPs4Selected);
        Assert.Equal("10.0.0.99", emptyIp.TargetIp);

        // Manual true preserved on unknown.
        var manualTrue = Ps4ConsoleSelection.RecordManualToggle(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.15",
            isChecked: true);
        var manualUnknown = Ps4ConsoleSelection.Resolve(
            manualTrue,
            "10.0.0.15",
            DetectedConsoleKind.Unknown);
        Assert.True(manualUnknown.IsPs4Selected);
        Assert.False(manualUnknown.IsAutoSelected);

        // Auto-selected PS4 switching to initially unresolved IP keeps IsAutoSelected,
        // so resolving that new IP as PS5 still clears to false.
        var autoPs4 = Ps4ConsoleSelection.Resolve(
            Ps4ConsoleSelectionState.Initial,
            "10.0.0.15",
            DetectedConsoleKind.Ps4);
        var switchedUnknown = Ps4ConsoleSelection.Resolve(
            autoPs4,
            "10.0.0.30",
            DetectedConsoleKind.Unknown);
        Assert.True(switchedUnknown.IsPs4Selected);
        Assert.True(switchedUnknown.IsAutoSelected);
        Assert.Equal("10.0.0.30", switchedUnknown.TargetIp);
        Assert.Equal(DetectedConsoleKind.Unknown, switchedUnknown.TargetKind);

        var resolvedPs5 = Ps4ConsoleSelection.Resolve(
            switchedUnknown,
            "10.0.0.30",
            DetectedConsoleKind.Ps5);
        Assert.False(resolvedPs5.IsPs4Selected);
        Assert.False(resolvedPs5.IsAutoSelected);
    }

    [Fact]
    public void ClassifyLiveProbe_DistinguishesPs5Ps4AndAmbiguousResults()
    {
        Assert.Equal(DetectedConsoleKind.Ps5, Ps4ConsoleSelection.ClassifyLiveProbe(true, false, "offline"));
        Assert.Equal(DetectedConsoleKind.Ps5, Ps4ConsoleSelection.ClassifyLiveProbe(true, true, "offline"));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyLiveProbe(true, null, "offline"));
        Assert.Equal(DetectedConsoleKind.Ps4, Ps4ConsoleSelection.ClassifyLiveProbe(false, null, "rpi"));
        Assert.Equal(DetectedConsoleKind.Ps4, Ps4ConsoleSelection.ClassifyLiveProbe(false, null, "goldhen"));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyLiveProbe(false, null, "offline"));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyLiveProbe(false, null, ""));
    }

    [Fact]
    public void ClassifyConsoleProbe_DistinguishesReceiverPs4AndOffline()
    {
        Assert.Equal(DetectedConsoleKind.Ps5, Ps4ConsoleSelection.ClassifyConsoleProbe(true, false, "receiver"));
        Assert.Equal(DetectedConsoleKind.Ps5, Ps4ConsoleSelection.ClassifyConsoleProbe(true, true, "receiver"));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyConsoleProbe(true, null, "receiver"));
        Assert.Equal(DetectedConsoleKind.Ps4, Ps4ConsoleSelection.ClassifyConsoleProbe(true, null, "rpi"));
        Assert.Equal(DetectedConsoleKind.Ps4, Ps4ConsoleSelection.ClassifyConsoleProbe(true, null, "goldhen"));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyConsoleProbe(false, false, "receiver"));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyConsoleProbe(false, null, "rpi"));
    }

    [Fact]
    public void ClassifyDiscovered_ClassifiesKnownDiscoverySources()
    {
        Assert.Equal(DetectedConsoleKind.Ps4, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.15", null, "ps4-rpi")));
        Assert.Equal(DetectedConsoleKind.Ps4, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.15", null, "ps4-goldhen")));
        Assert.Equal(DetectedConsoleKind.Ps5, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.30", null, "beacon")));
        Assert.Equal(DetectedConsoleKind.Ps5, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.30", false, "sweep")));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.30", null, "sweep")));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.30", null, "loader-sweep")));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.30", null, "port-open")));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyDiscovered(new ConsoleFound("10.0.0.30", null, "beacon-unverified")));
        Assert.Equal(DetectedConsoleKind.Unknown, Ps4ConsoleSelection.ClassifyDiscovered(null));
    }
}

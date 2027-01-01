using System;

namespace LoopDPI.Core;

public enum DetectedConsoleKind
{
    Unknown = 0,
    Ps4 = 1,
    Ps5 = 2,
}

public readonly record struct Ps4ConsoleSelectionState(
    bool IsPs4Selected,
    bool IsAutoSelected,
    string? TargetIp,
    DetectedConsoleKind TargetKind,
    string? ManualOverrideIp,
    bool? ManualOverrideValue,
    DetectedConsoleKind ManualOverrideKind)
{
    public static Ps4ConsoleSelectionState Initial { get; } = new(
        IsPs4Selected: false,
        IsAutoSelected: false,
        TargetIp: null,
        TargetKind: DetectedConsoleKind.Unknown,
        ManualOverrideIp: null,
        ManualOverrideValue: null,
        ManualOverrideKind: DetectedConsoleKind.Unknown);
}

public static class Ps4ConsoleSelection
{
    public static Ps4ConsoleSelectionState RecordManualToggle(
        Ps4ConsoleSelectionState state,
        string? currentIp,
        bool isChecked)
    {
        string? ip = NormalizeIp(currentIp);
        DetectedConsoleKind kindForIp = SameIp(state.TargetIp, ip)
            ? state.TargetKind
            : DetectedConsoleKind.Unknown;

        return new Ps4ConsoleSelectionState(
            IsPs4Selected: isChecked,
            IsAutoSelected: false,
            TargetIp: ip ?? state.TargetIp,
            TargetKind: kindForIp,
            ManualOverrideIp: ip,
            ManualOverrideValue: isChecked,
            ManualOverrideKind: kindForIp);
    }

    public static Ps4ConsoleSelectionState Resolve(
        Ps4ConsoleSelectionState state,
        string? targetIp,
        DetectedConsoleKind detectedKind)
    {
        string? ip = NormalizeIp(targetIp);
        if (detectedKind == DetectedConsoleKind.Unknown || ip == null)
        {
            if (ip == null || state.TargetIp == null || SameIp(state.TargetIp, ip))
                return ip != null && state.TargetIp == null ? state with { TargetIp = ip } : state;

            return new Ps4ConsoleSelectionState(
                IsPs4Selected: state.IsPs4Selected,
                IsAutoSelected: state.IsAutoSelected,
                TargetIp: ip,
                TargetKind: DetectedConsoleKind.Unknown,
                ManualOverrideIp: null,
                ManualOverrideValue: null,
                ManualOverrideKind: DetectedConsoleKind.Unknown);
        }

        if (detectedKind == DetectedConsoleKind.Ps4)
        {
            bool hasManualOverrideForThisPs4 =
                SameIp(state.ManualOverrideIp, ip)
                && state.ManualOverrideValue.HasValue
                && state.ManualOverrideKind != DetectedConsoleKind.Ps5;

            if (hasManualOverrideForThisPs4)
            {
                return new Ps4ConsoleSelectionState(
                    IsPs4Selected: state.ManualOverrideValue!.Value,
                    IsAutoSelected: false,
                    TargetIp: ip,
                    TargetKind: DetectedConsoleKind.Ps4,
                    ManualOverrideIp: ip,
                    ManualOverrideValue: state.ManualOverrideValue,
                    ManualOverrideKind: DetectedConsoleKind.Ps4);
            }

            return new Ps4ConsoleSelectionState(
                IsPs4Selected: true,
                IsAutoSelected: true,
                TargetIp: ip,
                TargetKind: DetectedConsoleKind.Ps4,
                ManualOverrideIp: null,
                ManualOverrideValue: null,
                ManualOverrideKind: DetectedConsoleKind.Unknown);
        }

        // DetectedConsoleKind.Ps5
        bool explicitOptInForThisTarget =
            !state.IsAutoSelected
            && SameIp(state.ManualOverrideIp, ip)
            && state.ManualOverrideValue == true
            && state.ManualOverrideKind != DetectedConsoleKind.Ps4;

        if (explicitOptInForThisTarget)
        {
            return new Ps4ConsoleSelectionState(
                IsPs4Selected: true,
                IsAutoSelected: false,
                TargetIp: ip,
                TargetKind: DetectedConsoleKind.Ps5,
                ManualOverrideIp: ip,
                ManualOverrideValue: true,
                ManualOverrideKind: DetectedConsoleKind.Ps5);
        }

        bool keepManualFalse =
            SameIp(state.ManualOverrideIp, ip)
            && state.ManualOverrideValue == false
            && state.ManualOverrideKind != DetectedConsoleKind.Ps4;

        return new Ps4ConsoleSelectionState(
            IsPs4Selected: false,
            IsAutoSelected: false,
            TargetIp: ip,
            TargetKind: DetectedConsoleKind.Ps5,
            ManualOverrideIp: keepManualFalse ? ip : null,
            ManualOverrideValue: keepManualFalse ? false : null,
            ManualOverrideKind: keepManualFalse ? DetectedConsoleKind.Ps5 : DetectedConsoleKind.Unknown);
    }

    public static DetectedConsoleKind ClassifyLiveProbe(bool apiOk, bool? busy, string? ps4Mode)
    {
        if (apiOk)
            return busy.HasValue ? DetectedConsoleKind.Ps5 : DetectedConsoleKind.Unknown;

        return IsRecognizedPs4Mode(ps4Mode) ? DetectedConsoleKind.Ps4 : DetectedConsoleKind.Unknown;
    }

    public static DetectedConsoleKind ClassifyConsoleProbe(bool found, bool? busy, string? mode)
    {
        if (!found)
            return DetectedConsoleKind.Unknown;

        if (string.Equals(mode, "receiver", StringComparison.OrdinalIgnoreCase))
            return busy.HasValue ? DetectedConsoleKind.Ps5 : DetectedConsoleKind.Unknown;

        return IsRecognizedPs4Mode(mode) ? DetectedConsoleKind.Ps4 : DetectedConsoleKind.Unknown;
    }

    public static DetectedConsoleKind ClassifyDiscovered(ConsoleFound? found)
    {
        if (found == null || string.IsNullOrWhiteSpace(found.Source))
            return DetectedConsoleKind.Unknown;

        if (found.Source.StartsWith("ps4-", StringComparison.OrdinalIgnoreCase))
            return DetectedConsoleKind.Ps4;

        if (string.Equals(found.Source, "beacon", StringComparison.OrdinalIgnoreCase))
            return DetectedConsoleKind.Ps5;

        if (string.Equals(found.Source, "sweep", StringComparison.OrdinalIgnoreCase))
            return found.Busy.HasValue ? DetectedConsoleKind.Ps5 : DetectedConsoleKind.Unknown;

        return DetectedConsoleKind.Unknown;
    }

    private static bool IsRecognizedPs4Mode(string? mode) =>
        !string.IsNullOrWhiteSpace(mode)
        && !string.Equals(mode, "offline", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(mode, "receiver", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
            return null;
        return ip.Trim();
    }

    private static bool SameIp(string? a, string? b)
    {
        string? na = NormalizeIp(a);
        string? nb = NormalizeIp(b);
        return na != null && nb != null && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }
}

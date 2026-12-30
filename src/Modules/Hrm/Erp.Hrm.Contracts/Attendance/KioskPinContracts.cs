namespace Erp.Hrm.Contracts.Attendance;

/// <summary>The permission of HR over the PINs of the shared check-in screen (G21, R-3408): see who has one and hand out start codes. It gives nobody a PIN to read: none is kept.</summary>
public static class KioskPinPermissions
{
    public const string Manage = "hrm.kiosk_pins.manage";

    public static IReadOnlyList<string> HandWritten { get; } = [Manage];
}

/// <summary>
/// Events of the PINs of the shared check-in screen (G21, R-3406, R-3409): kept in the security log and in the change log of the employment; the first two, and a PIN chosen at a shared screen, are also a notice to the person (a code and a chosen PIN cannot be muted, R-3827). None carries a PIN, a
/// code or a number that was typed.
/// </summary>
public static class KioskPinEvents
{
    /// <summary>HR gave out a start code; an earlier PIN ended with it.</summary>
    public const string StartCodeGiven = "hrm.kiosk_pin.start_code";

    /// <summary>Too many wrong PINs for one person at one screen: that screen takes none for the person for a while.</summary>
    public const string Paused = "hrm.kiosk_pin.paused";

    /// <summary>The person chose a PIN, on their own page or at the screen with a start code.</summary>
    public const string Chosen = "hrm.kiosk_pin.chosen";

    public const string AggregateType = "hrm.employment";
}

/// <summary>Where a PIN was chosen (<c>hrm.kiosk_pins.set_via</c>).</summary>
public static class KioskPinPlaces
{
    public const string OwnPage = "own_page";
    public const string SharedScreen = "shared_screen";
}

/// <summary>Whether the shared screen asks for a PIN (R-3407).</summary>
public static class KioskPinModes
{
    /// <summary>The number alone is enough, as shipped.</summary>
    public const string Off = "off";

    /// <summary>Whoever has a PIN is asked for it; whoever has none goes on with the number alone until the named day.</summary>
    public const string Changeover = "changeover";

    /// <summary>Everybody needs a PIN.</summary>
    public const string Required = "required";
}

/// <summary>What HR sees of one person (R-3408).</summary>
public static class KioskPinStates
{
    public const string Set = "set";
    public const string Waiting = "waiting";
    public const string None = "none";

    public static IReadOnlyList<string> All { get; } = [Set, Waiting, None];
}

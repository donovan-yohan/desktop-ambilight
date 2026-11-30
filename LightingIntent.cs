namespace DesktopAmbient;

// Owned by the WinForms thread. A stop/off permanently retires work already awaiting a connection.
internal sealed class LightingIntent
{
    internal bool Off { get; private set; }
    internal bool Armed { get; private set; }
    internal long Revision { get; private set; }
    internal string? BlackoutError { get; private set; }
    private string? diagnosticRestoreError;

    internal LightingReply Status => Off
        ? BlackoutError is null ? LightingReply.Off : LightingReply.BlackoutUnconfirmed
        : Armed ? LightingReply.On : LightingReply.Stopped;

    internal bool Arm(bool explicitOn = false)
    {
        if (Armed || (Off && !explicitOn)) return false;
        Off = false;
        Armed = true;
        return true;
    }

    internal void Stop()
    {
        Armed = false;
        Revision++;
    }

    internal void TurnOff()
    {
        Off = true;
        Stop();
    }

    internal void CompleteOff(Action blackout, string? restoreFailure, bool lostBindings)
    {
        // A normal On frame cannot reconcile a retired diagnostic's writes to unmanaged LEDs.
        diagnosticRestoreError ??= restoreFailure;
        List<string> failures = [];
        if (diagnosticRestoreError is not null) failures.Add($"Lighting test restoration: {diagnosticRestoreError}");
        if (lostBindings) failures.Add("A previous OpenRGB binding was lost and its LEDs could not be confirmed.");
        try { blackout(); }
        catch (Exception error) { failures.Add(error.Message); }
        BlackoutError = failures.Count == 0 ? null : string.Join(" ", failures);
    }

    internal bool Admits(long revision) => !Off && revision == Revision;
}

internal enum LightingCommand : byte { On = 1, Off, Status, Toggle }
internal enum LightingReply : byte { On = 1, Off, Stopped, BlackoutUnconfirmed, Unavailable, Invalid }

internal static class LightingProtocol
{
    internal static LightingCommand? Parse(string[] args) => args switch
    {
        ["on"] => LightingCommand.On,
        ["off"] => LightingCommand.Off,
        ["status"] => LightingCommand.Status,
        ["toggle"] => LightingCommand.Toggle,
        _ => null
    };

    internal static bool IsCommand(byte value) => value is >= (byte)LightingCommand.On and <= (byte)LightingCommand.Toggle;

    internal static (string Text, int ExitCode) Describe(LightingReply reply) => reply switch
    {
        LightingReply.On => ("on", 0),
        LightingReply.Off => ("off", 0),
        LightingReply.Stopped => ("stopped", 0),
        LightingReply.BlackoutUnconfirmed => ("off-unconfirmed", 4),
        LightingReply.Unavailable => ("unavailable", 3),
        _ => ("invalid-response", 3)
    };
}

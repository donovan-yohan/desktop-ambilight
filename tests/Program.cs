using DesktopAmbient;
using OpenRGB.NET;
using DrawingColor = System.Drawing.Color;
using SdkColor = OpenRGB.NET.Color;

Run("pending_connection_cannot_adopt_across_off_on", () =>
{
    var gate = new LightingIntent();
    Require(gate.Arm(), "Could not arm normally");
    var old = gate.Revision;
    gate.TurnOff();
    Require(gate.Off && !gate.Armed && !gate.Arm() && !gate.Admits(old), "Off admitted old or automatic work");
    Require(gate.Arm(explicitOn: true) && !gate.Arm() && !gate.Admits(old) && gate.Admits(gate.Revision),
        "Re-arm revived old work or failed to admit fresh work");
    var current = gate.Revision;
    gate.Stop();
    Require(!gate.Off && !gate.Armed && !gate.Admits(current) && gate.Arm(), "Stop confused holding with master Off");
});
Run("opt_in_shortcut_codec", () =>
{
    var optIn = LightingShortcut.Default with { Enabled = true, Key = 0x78 };
    Require(!LightingShortcut.Default.Enabled && LightingShortcut.Default.IsValid, "Shortcut is not opt-in");
    Require(LightingShortcutSettings.Decode(LightingShortcutSettings.Encode(optIn)) == optIn, "Shortcut did not round trip");
    foreach (var invalid in new[] { null, "1:0:76", "1:4:76", "1:2:123", "1:240:76", "2:2:76", "1:2:76:extra" })
        Require(LightingShortcutSettings.Decode(invalid) == LightingShortcut.Default, "Invalid settings enabled a hotkey");
});
Run("unchanged_conflicted_shortcut_does_not_block_settings_save", () =>
{
    var current = LightingShortcut.Default with { Enabled = true };
    var attempted = new List<LightingShortcut>();
    string? TryApply(LightingShortcut requested)
    {
        attempted.Add(requested);
        return requested.Enabled ? "Shortcut already in use" : null;
    }
    var edited = current with { Key = 'K' };
    var disabled = current with { Enabled = false };
    Require(LightingShortcutSettings.SaveChange(current, current, TryApply) is null && attempted.Count == 0,
        "Unchanged shortcut tried to register and blocked unrelated settings");
    Require(LightingShortcutSettings.SaveChange(current, edited, TryApply) == "Shortcut already in use" &&
        LightingShortcutSettings.SaveChange(current, disabled, TryApply) is null && attempted.SequenceEqual(new[] { edited, disabled }),
        "An intentional shortcut change or disable did not reach the registration owner");
});
Run("verification_hardware_commands_require_both_writer_leases", () =>
{
    var fixture = Directory.CreateTempSubdirectory("ambient-writer-test-");
    try
    {
        var root = fixture.FullName;
        var mutexName = $"DesktopAmbient-test-{Guid.NewGuid():N}";
        var differentSession = $"DesktopAmbient-test-{Guid.NewGuid():N}";
        var writerCommands = new[] { "--inventory", "--backend-probe", "--gpu-test" };
        var observationCommands = new[] { "--diagnostic-inventory", "--verify", "--import-check", "--cosmiq-sample",
            "--lamp-feed-test", "--window-capture-test", "--capture-test", "--capture-once" };
        var writerCalls = 0;
        int Writer() { writerCalls++; return 37; }

        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = Task.Run(() => ProfileStore.WithWorkingWriter(root, () =>
        {
            held.Set();
            Require(release.Wait(TimeSpan.FromSeconds(5)), "Fixture owner did not receive release");
            return true;
        }, () => false, mutexName));
        try
        {
            Require(held.Wait(TimeSpan.FromSeconds(5)), "Fixture owner did not acquire both leases");
            foreach (var command in writerCommands)
            {
                Refuse<InvalidOperationException>(() => ProfileStore.WithVerificationWriter(root, command, Writer, mutexName), "Desktop Ambient is running");
                Refuse<IOException>(() => ProfileStore.WithVerificationWriter(root, command, Writer, differentSession), "working-layout lock");
            }
            Require(writerCalls == 0, "A blocked hardware command reached dispatch");
            foreach (var command in observationCommands)
                Require(ProfileStore.WithVerificationWriter(root, command, () => 19, mutexName) == 19,
                    $"Read-only or isolated verification was blocked: {command}");
        }
        finally { release.Set(); Require(owner.GetAwaiter().GetResult(), "Fixture writer never acquired"); }

        foreach (var command in writerCommands)
            Require(ProfileStore.WithVerificationWriter(root, command, Writer, mutexName) == 37,
                $"{command} did not proceed when both leases were available");
        Require(writerCalls == writerCommands.Length, "Not every hardware command dispatched exactly once after release");
    }
    finally { fixture.Delete(recursive: true); }
});
Run("strict_script_verbs_and_status_codes", () =>
{
    Require(LightingProtocol.Parse(["on"]) == LightingCommand.On && LightingProtocol.Parse(["off"]) == LightingCommand.Off &&
        LightingProtocol.Parse(["status"]) == LightingCommand.Status && LightingProtocol.Parse(["toggle"]) == LightingCommand.Toggle,
        "A documented verb is missing");
    Require(LightingProtocol.Parse([]) is null && LightingProtocol.Parse(["ON"]) is null &&
        LightingProtocol.Parse(["on", "off"]) is null && !LightingProtocol.IsCommand(255), "Malformed command was admitted");
    Require(LightingProtocol.Describe(LightingReply.On) == ("on", 0) && LightingProtocol.Describe(LightingReply.Off) == ("off", 0) &&
        LightingProtocol.Describe(LightingReply.Stopped) == ("stopped", 0) &&
        LightingProtocol.Describe(LightingReply.BlackoutUnconfirmed) == ("off-unconfirmed", 4) &&
        LightingProtocol.Describe(LightingReply.Unavailable) == ("unavailable", 3), "Command outcomes were not distinguishable");
});
Run("malformed_cli_exits_before_native_transport", () =>
{
    var original = Console.Error;
    using var error = new StringWriter();
    try
    {
        Console.SetError(error);
        Require(LightingPipe.RunCli(["toggle", "extra"]) == 2 && error.ToString().Contains("--lights on|off|status|toggle"),
            "Malformed request was not rejected with usage before contacting the pipe");
    }
    finally { Console.SetError(original); }
});
Run("failed_diagnostics_restore_never_writes_after_retirement", () =>
{
    var calls = new List<bool>();
    var session = new LedDiagnosticSession(new Dictionary<int, SdkColor[]> { [0] = [new(1, 2, 3)] }, (_, restoring) =>
    {
        calls.Add(restoring);
        if (restoring) throw new IOException("Fixture restore failed");
    });
    LedDiagnosticTarget target = new("Managed", 0, 0, 1);
    session.Identify(target, 0);
    Refuse<IOException>(session.RestoreAndRetire, "Fixture restore failed");
    session.Identify(target, 2000);
    session.Tick(3000);
    session.Stop();
    Require(calls.SequenceEqual(new[] { false, true }) && session.Retired && !session.Active && session.RestorePending,
        "Retired timer or close restored stale colours");
});
Run("failed_diagnostic_restore_remains_unconfirmed_across_repeat_and_rearm", () =>
{
    var managedBlackouts = 0;
    var writes = 0;
    var session = new LedDiagnosticSession(new Dictionary<int, SdkColor[]> { [0] = [new(1, 2, 3)] }, (_, restoring) =>
    {
        writes++;
        if (restoring) throw new IOException("Controlled unmanaged restore failure");
    });
    session.Identify(new("Fixture", 0, 0, 1), 0);
    var intent = new LightingIntent();
    Require(intent.Arm(), "Fixture failed to arm");
    intent.TurnOff();
    string? failure = null;
    try { session.RestoreAndRetire(); }
    catch (IOException error) { failure = error.Message; }
    Require(failure is not null && session.Retired, "A diagnostic restore failure must reach the Off owner");
    intent.CompleteOff(() => managedBlackouts++, failure, lostBindings: false);
    Require(intent.Status == LightingReply.BlackoutUnconfirmed, "First Off concealed diagnostic restore failure");
    intent.TurnOff();
    intent.CompleteOff(() => managedBlackouts++, null, lostBindings: false);
    Require(intent.Status == LightingReply.BlackoutUnconfirmed, "Repeat Off concealed retired diagnostic failure");
    Require(intent.Arm(explicitOn: true) && intent.Status == LightingReply.On, "Diagnostic uncertainty must not prevent normal re-arm");
    session.Stop(); // A retained close cannot replay the old, full-device snapshot when normal output resumes.
    intent.TurnOff();
    intent.CompleteOff(() => managedBlackouts++, null, lostBindings: false);
    Require(intent.Status == LightingReply.BlackoutUnconfirmed && intent.BlackoutError!.Contains(failure!) &&
        managedBlackouts == 3 && writes == 2, "Re-arm concealed unrestored LEDs or replayed old diagnostic output");
});
Run("source_blackout_does_not_seed_first_dim_colour", () =>
{
    var history = new LightingFrameHistory();
    var a = Plans()[0];
    var b = a with { Zone = "Second" };
    const float smoothing = .95f;
    var bright = DrawingColor.FromArgb(200, 100, 50);
    var dim = DrawingColor.FromArgb(6, 4, 2);
    _ = history.Remember(a, [bright, bright], smoothing);
    _ = history.Remember(b, [bright, bright], smoothing);
    Require(history.Blackout(a).Concat(history.Blackout(a)).All(c => c.ToArgb() == DrawingColor.Black.ToArgb()),
        "Blackout did not override an existing visible sample");
    foreach (var zone in new[] { a, b })
        Require(history.Remember(zone, [dim, dim], smoothing).All(c => c == dim), "First dim sample smoothed from black or pre-blackout colours");
    var next = history.Remember(a, [bright, bright], smoothing)[0];
    Require(next.R > dim.R && next.R < bright.R, "The next ordinary frame did not restore smoothing");
});
Run("unbound_off_does_not_read_or_write_hardware", () =>
{
    using var wire = new FakeOpenRgb();
    using var output = Connect(wire);
    var before = wire.Count;
    output.BlackoutForMasterOff();
    Require(wire.Count == before && output.MasterOutputSuspended, "Unbound Off touched the SDK or left admission open");
});
Run("scoped_blackout_ack_fences_stale_frame_and_resumes_same_client", () =>
{
    using var wire = new FakeOpenRgb();
    using var output = Connect(wire);
    var plans = output.Bind(Plans());
    var frame = Frame();
    output.WriteFrame(plans, frame, Neutral());
    output.ValidateInventory(); // Positive queue marker after full-device frame.
    Require(wire.Colors(0)[0] == 0x010203 && wire.PacketsSince(0).Contains(CommandId.UpdateLeds), "Missing nonblack precondition");
    wire.Seed(0, 1, 0xB1B2B3); // Unplaced point in a mapped header; changed after App bind.
    wire.Seed(0, 2, 0xC1C2C3); // Entirely unmanaged sibling zone on full-frame device.
    wire.Seed(0, 3, 0xD1D2D3); // Explicitly disabled zone is managed.
    var before = wire.Count;
    output.BlackoutForMasterOff();
    Require(wire.PacketsSince(before).SequenceEqual(new[] { CommandId.RequestControllerCount, CommandId.RequestControllerData,
        CommandId.RequestControllerData, CommandId.UpdateSingleLed, CommandId.UpdateZoneLeds, CommandId.RequestControllerData }),
        "Off did not issue only scoped writes followed by same-controller readback");
    Require(wire.Colors(0).SequenceEqual(new uint[] { 0, 0xB1B2B3, 0xC1C2C3, 0 }) && wire.Colors(1).SequenceEqual(new uint[] { 0xA0A0A0 }),
        "Off missed an owned LED or changed an unmanaged one");
    before = wire.Count;
    output.WriteFrame(plans, Frame(DrawingColor.Red), Neutral());
    output.ValidateInventory();
    Require(wire.PacketsSince(before).All(p => p is CommandId.RequestControllerCount or CommandId.RequestControllerData) && wire.Colors(0)[0] == 0,
        "A stale frame overwrote the blackout");
    wire.Seed(0, 2, 0xE1E2E3);
    before = wire.Count;
    output.RefreshAfterMasterOff();
    plans = output.Bind(Plans(), preserveModes: true);
    output.ResumeMasterOutput();
    output.WriteFrame(plans, frame, Neutral()); // Same colour as before blackout, not a cache no-op.
    output.ValidateInventory();
    Require(wire.PacketsSince(before).Count(p => p == CommandId.UpdateLeds) == 1 &&
        !wire.PacketsSince(before).Any(p => p is CommandId.SetCustomMode or CommandId.ResizeZone) &&
        wire.Colors(0)[0] == 0x010203 && wire.Colors(0)[2] == 0xE1E2E3, "Resume failed to refresh colour or reset a sibling/mode");
});
Run("rejected_rebind_preserves_previously_bound_output_scope", () =>
{
    using var wire = new FakeOpenRgb();
    using var output = Connect(wire);
    var plans = output.Bind(Plans());
    output.WriteFrame(plans, Frame(), Neutral());
    output.ValidateInventory();
    Require(wire.Colors(0)[0] == 0x010203, "The established binding did not send colour");
    var (rejected, reason) = output.BindOrHold([.. Plans(), new("Missing controller", "Newly enabled", [new(1, 2)], [1])],
        preserveModes: true);
    Require(rejected is null && reason?.Contains("Device not detected: Missing controller", StringComparison.Ordinal) == true &&
        output.HasBoundZones && output.MasterOutputSuspended, "Rejected rebind must pause while retaining committed ownership");
    output.WriteFrame(plans, Frame(DrawingColor.Red), Neutral());
    output.ValidateInventory();
    Require(wire.Colors(0)[0] == 0x010203, "An old ordinary frame changed LEDs after the rejected rebind");
    var intent = new LightingIntent();
    intent.TurnOff();
    intent.CompleteOff(output.BlackoutForMasterOff, null, lostBindings: false);
    Require(intent.Status == LightingReply.Off && wire.Colors(0)[0] == 0 && wire.Colors(1).SequenceEqual(new uint[] { 0xA0A0A0 }),
        "Valid old binding could not be blacked out without touching independent output");
});
Run("stale_inventory_closes_gate_without_blackout_write", () =>
{
    using var wire = new FakeOpenRgb();
    using var output = Connect(wire);
    var plans = output.Bind(Plans());
    output.WriteFrame(plans, Frame(), Neutral());
    output.ValidateInventory();
    wire.ChangeControllerIdentity();
    var before = wire.Count;
    Refuse<InvalidOperationException>(output.BlackoutForMasterOff, "inventory or mode changed");
    output.WriteFrame(plans, Frame(DrawingColor.Red), Neutral());
    Refuse<InvalidOperationException>(output.ValidateInventory, "Lighting devices changed"); // Drain the SDK queue even for this invalid binding.
    Require(output.MasterOutputSuspended && !wire.PacketsSince(before).Any(p => p is CommandId.UpdateSingleLed or CommandId.UpdateZoneLeds or CommandId.UpdateLeds) && wire.Colors(0)[0] != 0,
        "Changed controller was blacked out or output was not fenced");
});
Run("dropped_blackout_packet_cannot_ack_success", () =>
{
    using var wire = new FakeOpenRgb();
    using var output = Connect(wire);
    var plans = output.Bind(Plans());
    output.WriteFrame(plans, Frame(), Neutral());
    output.ValidateInventory();
    wire.DropNextSingleWrite();
    Refuse<InvalidOperationException>(output.BlackoutForMasterOff, "did not report black");
    Require(output.MasterOutputSuspended && wire.Colors(0)[0] != 0, "Negative readback precondition was not reached");
    output.BlackoutForMasterOff();
    Require(wire.Colors(0)[0] == 0, "A fresh repeat Off did not recover");
});

static OpenRgbOutput Connect(FakeOpenRgb wire) => new(new OpenRgbClient("127.0.0.1", wire.Port, "LightingControlTests", true, 1500), null, false);
static RamCalibration Neutral() => new(RamColourBalance.Neutral, RamColourBalance.Neutral);
static ZonePlan[] Plans() =>
[
    new(FakeOpenRgb.Motherboard, "Mapped", [new(1, 2), null], [1, 0]),
    new(FakeOpenRgb.Motherboard, "Disabled", [null], [0], Blackout: true)
];
static Dictionary<(string, string), DrawingColor[]> Frame(DrawingColor? managed = null) => new()
{
    [(FakeOpenRgb.Motherboard, "Mapped")] = [managed ?? DrawingColor.FromArgb(3, 2, 1), DrawingColor.Black],
    [(FakeOpenRgb.Motherboard, "Disabled")] = [DrawingColor.Black]
};
static void Run(string name, Action test) { test(); Console.WriteLine($"PASS {name}"); }
static void Require(bool valid, string message) { if (!valid) throw new InvalidOperationException(message); }
static void Refuse<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T error) when (error.Message.Contains(message, StringComparison.Ordinal)) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}: {message}");
}

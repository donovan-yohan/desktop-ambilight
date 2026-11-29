using System.Text.Json;

namespace DesktopAmbient;

internal static class ProfileVerification
{
    internal static void Run(string root)
    {
        var fixtureRoot = Path.Combine(root, "verification", $"profiles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            RoundTrip(fixtureRoot);
            CliStorage(fixtureRoot);
            CliPatch(fixtureRoot);
            CliActivation(fixtureRoot);
        }
        finally { Directory.Delete(fixtureRoot, recursive: true); }
    }

    private static void RoundTrip(string root)
    {
        var store = new ProfileStore(root);
        var layout = Layout();
        Require(store.List().Length == 0, "A new store must be empty.");
        store.Save("Film Night", layout);
        var loaded = store.Load("Film Night");
        Require(store.List().SequenceEqual(new[] { "Film Night" }), "List must return the saved profile name.");
        Require(loaded.Groups.Select(g => g.Id).SequenceEqual(new[] { "light-A", "LIGHT-A" }) &&
            loaded.Groups[0].Position == new Position(14.25f, -20.5f, 2.25f, 4.5f, 71, 1) &&
            !loaded.Groups[0].Enabled && loaded.Groups[1].Enabled,
            "Profile must preserve exact IDs, independent scales, placement, and group enables.");
        Require(loaded.Monitor == layout.Monitor && loaded.MonitorHardwareId == layout.MonitorHardwareId &&
            loaded.WindowSource is null && !loaded.UseCornerLampFeed && loaded.Brightness == 124 && loaded.Saturation == -16 &&
            loaded.Lift == 27 && loaded.Contrast == 31 && loaded.Vibrance == -11 && loaded.HueShiftDegrees == -72 && loaded.PixelBlockSize == 8 &&
            loaded.Smoothing == 62 && loaded.CaptureFps == 17 && loaded.RamBalance == new RamColourBalance(90, 110, 80) &&
            loaded.RamWhiteBalance == new RamColourBalance(100, 120, 210),
            "Profile must preserve source and processing controls.");
    }

    private static void CliStorage(string root)
    {
        var layoutPath = Path.Combine(root, "layout.json");
        var sourcePath = Path.Combine(root, "incoming.json");
        var namedPath = Path.Combine(root, "profiles", "Evening.json");
        Refused(Cli(root, "save", "Evening"), "Save without a working JSON must not import a layout.");
        Require(!File.Exists(layoutPath) && !File.Exists(namedPath), "A refused save must not create a layout.");
        Layout().Save(layoutPath);
        var active = File.ReadAllBytes(layoutPath);
        RequireChange(Cli(root, "save", "Evening"), "save", "Evening");
        var previous = File.ReadAllBytes(namedPath);
        Refused(Cli(root, "save", "evening"), "Save must not overwrite a name, even with different casing.");
        Require(File.ReadAllBytes(namedPath).SequenceEqual(previous), "Refused save changed profile bytes.");
        Require(Success(Cli(root, "list")).EnumerateArray().Select(x => x.GetString())
            .SequenceEqual(new[] { "Evening", "Film Night" }), "CLI list must emit sorted names as JSON.");
        Require(Success(Cli(root, "show", "EVENING")).GetProperty("Brightness").GetInt32() == 124,
            "CLI show must emit the full named snapshot as JSON.");

        var window = new WindowSourceIdentity(Path.Combine(root, "Lamp Fixture.exe"), "CanvasClass", "Evening Scene · Test");
        var imported = Layout();
        imported.Monitor = null;
        imported.MonitorHardwareId = null;
        imported.WindowSource = window;
        imported.Brightness = 82;
        imported.Save(sourcePath);
        Refused(Cli(root, "put", "Evening", sourcePath), "Put must require --replace for an existing name.");
        Require(File.ReadAllBytes(namedPath).SequenceEqual(previous), "Refused put changed profile bytes.");
        RequireChange(Cli(root, "put", "Evening", sourcePath, "--replace"), "put", "Evening");
        var changed = File.ReadAllBytes(namedPath);
        var roundTrip = new ProfileStore(root).Load("Evening");
        Require(roundTrip.WindowSource == window && roundTrip.Monitor is null && roundTrip.MonitorHardwareId is null &&
            !roundTrip.UseCornerLampFeed && roundTrip.Brightness == 82, "Put must replace and preserve exact app identity.");

        File.WriteAllText(sourcePath, """{"Groups":[],"Brightness":82}""");
        RequireChange(Cli(root, "put", "Legacy", sourcePath), "put", "Legacy");
        Require(new ProfileStore(root).Load("Legacy").HueShiftDegrees == 0 && AmbientLayout.LoadSnapshot(sourcePath).HueShiftDegrees == 0,
            "Old profiles and working layouts without hue must use a neutral shift.");

        foreach (var incompatible in new[]
        {
            "{\"Groups\":[", "{}",
            JsonSerializer.Serialize(new AmbientLayout { WindowSource = window with { Executable = "Lamp.exe" } }),
            JsonSerializer.Serialize(new AmbientLayout { UseCornerLampFeed = true, WindowSource = window })
        })
        {
            File.WriteAllText(sourcePath, incompatible);
            Refused(Cli(root, "put", "Evening", sourcePath, "--replace"), "Malformed or invalid sources must be refused.");
            Require(File.ReadAllBytes(namedPath).SequenceEqual(changed), "Invalid source changed profile bytes.");
        }
        foreach (var unsafeName in new[] { "", ".", "..", "../escape", @"..\escape", "C:temp", "new.json", "NUL", "lpt7", "COM¹", "trailing " })
            Refused(Cli(root, "save", unsafeName), $"Unsafe profile name '{unsafeName}' was accepted.");
        Refused(Cli(root, "list", "extra"), "Trailing arguments must not be ignored.");
        Require(File.ReadAllBytes(layoutPath).SequenceEqual(active), "Storage commands must not write the working layout.");
    }

    private static void CliPatch(string root)
    {
        var store = new ProfileStore(root);
        var input = Path.Combine(root, "patch.json");
        var activePath = Path.Combine(root, "layout.json");
        var active = File.ReadAllBytes(activePath);
        var named = Path.Combine(root, "profiles", "Film Night.json");
        File.WriteAllText(input, """
            { "Brightness": 93, "Saturation": 20, "HueShiftDegrees": 180, "CaptureFps": 18, "RamBalance": { "Red": 85, "Green": 101, "Blue": 113 },
              "RamWhiteBalance": null, "Groups": [{ "Id": "light-A", "Position": { "X": 16.5, "ScaleY": 5.75 }, "Enabled": true }] }
            """);
        RequireChange(Cli(root, "patch", "Film Night", input), "patch", "Film Night");
        var result = store.Load("Film Night");
        Require(result.Brightness == 93 && result.Saturation == 20 && result.HueShiftDegrees == 180 && result.CaptureFps == 18 &&
            result.RamBalance == new RamColourBalance(85, 101, 113) && result.RamWhiteBalance is null &&
            result.MonitorHardwareId == Layout().MonitorHardwareId && result.Contrast == 31,
            "Patch must update only specified palette and processing settings.");
        Require(result.Groups[0].Enabled && result.Groups[0].Position == new Position(16.5f, -20.5f, 2.25f, 5.75f, 71, 1) &&
            result.Groups[0].WireMap.SequenceEqual(new[] { 1, 0 }) && result.Groups[1].Enabled && result.Groups[1].Position is null,
            "Patch must merge only the exact group ID and specified placement fields.");

        var before = File.ReadAllBytes(named);
        foreach (var invalid in new[]
        {
            """{"Brightness":67,"Groups":[{"Id":"not-a-light","Enabled":false}]}""",
            """{"Groups":[{"Id":"light-a","Enabled":false}]}""",
            """{"Groups":[{"Id":"light-A","Enabled":true},{"Id":"light-A","Enabled":false}]}""",
            """{"Groups":[{"Id":"light-A","Zone":"Changed"}]}""",
            """{"Groups":[{"Id":"light-A","Enabled":1}]}""",
            """{"Groups":[{"Id":"light-A","Position":{"ScaleX":0}}]}""",
            """{"Groups":[{"Id":"light-A","Position":{"ScaleX":3.4e38}}]}""",
            """{"Groups":[{"Id":"light-A","Position":{"X":1e999}}]}""",
            """{"Groups":[{"Id":"LIGHT-A","Position":{"ScaleY":3}}]}""",
            """{"Brightness":200,"StartLightsOnOpen":true}""",
            """{"Brightness":15,"Brightness":87}""",
            """{"PixelBlockSize":3}""",
            """{"Saturation":101}""",
            """{"HueShiftDegrees":181}""",
            """{"HueShiftDegrees":-181}""",
            """{"HueShiftDegrees":1.5}""",
            """{"CaptureFps":"20"}""",
            """{"RamBalance":{"Red":1,"Green":2}}""",
            "{", "{}"
        })
        {
            File.WriteAllText(input, invalid);
            Refused(Cli(root, "patch", "Film Night", input), $"Invalid patch was accepted: {invalid}");
            Require(File.ReadAllBytes(named).SequenceEqual(before), "Invalid patch changed profile bytes.");
        }

        var withDuplicate = Layout();
        withDuplicate.Groups[1].Id = withDuplicate.Groups[0].Id;
        var duplicatePath = Path.Combine(root, "profiles", "Duplicate.json");
        File.WriteAllText(duplicatePath, JsonSerializer.Serialize(withDuplicate));
        var duplicateBytes = File.ReadAllBytes(duplicatePath);
        File.WriteAllText(input, """{"Groups":[{"Id":"light-A","Enabled":false}]}""");
        Refused(Cli(root, "patch", "Duplicate", input), "A stored duplicate exact ID must be rejected.");
        Require(File.ReadAllBytes(duplicatePath).SequenceEqual(duplicateBytes), "Patch changed a duplicate-ID snapshot.");
        Require(File.ReadAllBytes(activePath).SequenceEqual(active), "Patch must not change the active layout.");
    }

    private static void CliActivation(string root)
    {
        var store = new ProfileStore(root);
        var layoutPath = Path.Combine(root, "layout.json");
        var active = Layout();
        active.StartInTrayAtLogin = true;
        active.TurnOffLightsOnShutdown = true;
        active.Save(layoutPath);
        var preset = store.Load("Evening");
        preset.StartLightsOnOpen = true;
        store.Save("Evening", preset, replace: true);
        var namedPath = Path.Combine(root, "profiles", "Evening.json");
        var named = File.ReadAllBytes(namedPath);
        var before = File.ReadAllBytes(layoutPath);
        var mutexName = $"DesktopAmbient.ProfileVerification.{Guid.NewGuid():N}";
        using (var owner = new Mutex(true, mutexName, out var acquired))
        {
            Require(acquired, "Could not create the unique fixture app mutex.");
            try
            {
                var refused = Task.Run(() => Cli(root, ["activate", "Evening"], mutexName)).GetAwaiter().GetResult();
                Refused(refused, "Activation must refuse while another owner holds the app mutex.");
                Require(refused.Error.Contains("running", StringComparison.OrdinalIgnoreCase) &&
                    File.ReadAllBytes(layoutPath).SequenceEqual(before), "A busy app must leave the working bytes intact.");
            }
            finally { owner.ReleaseMutex(); }
        }
        using (ProfileStore.LockWorkingLayout(root))
        {
            Refused(Cli(root, ["activate", "Evening"], mutexName), "Activation must refuse a cross-session working-layout lock.");
            Require(File.ReadAllBytes(layoutPath).SequenceEqual(before), "An owned working-layout lock must leave the bytes intact.");
        }
        Refused(Cli(root, ["activate", "Duplicate"], mutexName), "Activation must validate the named snapshot.");
        Require(File.ReadAllBytes(layoutPath).SequenceEqual(before), "Invalid activation changed the working bytes.");
        RequireChange(Cli(root, ["activate", "Evening"], mutexName), "activate", "Evening");
        var applied = AmbientLayout.LoadSnapshot(layoutPath);
        Require(applied.WindowSource == preset.WindowSource && applied.Brightness == preset.Brightness &&
            applied.Groups[0].Position == preset.Groups[0].Position && !applied.Groups[0].Enabled &&
            !applied.StartLightsOnOpen && applied.StartInTrayAtLogin && applied.TurnOffLightsOnShutdown,
            "Activation must apply the preset without changing startup, tray or shutdown options.");
        Require(File.ReadAllBytes(namedPath).SequenceEqual(named) && !Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Any(),
            "Activation must not rewrite the preset or leave temporary files behind.");
    }

    private static (int Code, string Output, string Error) Cli(string root, params string[] args) => Cli(root, args, null);

    private static (int Code, string Output, string Error) Cli(string root, string[] args, string? mutexName)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var code = mutexName is null ? ProfileStore.RunCli(root, args) : ProfileStore.RunCli(root, args, mutexName);
            return (code, stdout.ToString(), stderr.ToString());
        }
        finally { Console.SetOut(previousOut); Console.SetError(previousError); }
    }

    private static JsonElement Success((int Code, string Output, string Error) result)
    {
        Require(result.Code == 0 && result.Error.Length == 0, $"Expected profile CLI success: {result.Error}");
        using var json = JsonDocument.Parse(result.Output);
        return json.RootElement.Clone();
    }

    private static void RequireChange((int Code, string Output, string Error) result, string operation, string name)
    {
        var receipt = Success(result);
        Require(receipt.TryGetProperty("operation", out var verb) && verb.GetString() == operation &&
            receipt.TryGetProperty("name", out var label) && label.GetString() == name,
            $"Expected a JSON receipt for {operation} {name}, got {result.Output}.");
    }

    private static void Refused((int Code, string Output, string Error) result, string message) =>
        Require(result.Code != 0 && result.Output.Length == 0 && !string.IsNullOrWhiteSpace(result.Error), message);

    private static AmbientLayout Layout() => new()
    {
        Groups =
        [
            new LightGroup { Id = "light-A", Name = "Accent", Device = "Fixture", Zone = "A", Width = 2, Height = 1,
                Points = [new(0, 0), new(1, 0)], WireMap = [1, 0], Position = new(14.25f, -20.5f, 2.25f, 4.5f, 71, 1),
                Enabled = false },
            new LightGroup { Id = "LIGHT-A", Name = "Fill", Device = "Fixture", Zone = "B", Width = 1, Height = 1,
                Points = [new(0, 0)], WireMap = [0] }
        ],
        Monitor = @"\\.\DISPLAY9",
        MonitorHardwareId = @"\\?\DISPLAY#PROFILE-FIXTURE",
        Brightness = 124, Saturation = -16, Lift = 27, Contrast = 31, Vibrance = -11, HueShiftDegrees = -72,
        PixelBlockSize = 8, Smoothing = 62, CaptureFps = 17,
        RamBalance = new(90, 110, 80), RamWhiteBalance = new(100, 120, 210)
    };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

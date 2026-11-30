using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopAmbient;

internal sealed class ProfileStore(string root)
{
    internal const int MaxNameLength = 64;
    internal const string AppMutexName = @"Local\Donovan.DesktopAmbient";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly string rootPath = Path.GetFullPath(root);
    private string ProfilesPath => Path.Combine(rootPath, "profiles");
    private string LayoutPath => Path.Combine(rootPath, "layout.json");
    private sealed record Receipt(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("operation")] string Operation);

    internal static FileStream LockWorkingLayout(string root)
    {
        var path = Path.Combine(Path.GetFullPath(root), ".layout-owner.lock");
        RequireRegularIfPresent(path);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error)
        {
            throw new IOException("Could not acquire the working-layout lock. Desktop Ambient may be running in another session.", error);
        }
    }

    internal static int RunCli(string root, string[] args) => RunCli(root, args, AppMutexName);

    // The mutex excludes the in-session owner; the file lease excludes another session using this checkout.
    internal static T WithWorkingWriter<T>(string root, Func<T> run, Func<T> onBusy, string mutexName = AppMutexName)
    {
        using var app = new Mutex(false, mutexName);
        bool ownsMutex;
        try { ownsMutex = app.WaitOne(0); }
        catch (AbandonedMutexException) { ownsMutex = true; }
        if (!ownsMutex) return onBusy();
        try
        {
            using var layout = LockWorkingLayout(root);
            return run();
        }
        finally { app.ReleaseMutex(); }
    }

    internal static int WithVerificationWriter(string root, string command, Func<int> run, string mutexName = AppMutexName) =>
        command is "--inventory" or "--backend-probe" or "--gpu-test"
            ? WithWorkingWriter(root, run, () => throw new InvalidOperationException("Desktop Ambient is running; close it before using this command."), mutexName)
            : run();

    // Verification uses a disposable mutex name, never the live application's mutex.
    internal static int RunCli(string root, string[] args, string appMutexName)
    {
        try
        {
            var store = new ProfileStore(root);
            object result;
            switch (args)
            {
                case ["list"]:
                    result = store.List();
                    break;
                case ["show", var name]:
                    result = store.Load(name);
                    break;
                case ["save", var name]:
                    CheckName(name);
                    RequireRegularIfPresent(store.LayoutPath);
                    store.Save(name, ReadSnapshot(store.LayoutPath));
                    result = new Receipt(name, "save");
                    break;
                case ["put", var name, var path, .. var options] when options is [] or ["--replace"]:
                    CheckName(name);
                    store.Save(name, ReadSnapshot(path), replace: options.Length != 0);
                    result = new Receipt(name, "put");
                    break;
                case ["patch", var name, var path]:
                    store.Patch(name, path);
                    result = new Receipt(name, "patch");
                    break;
                case ["activate", var name]:
                    store.Activate(name, appMutexName);
                    result = new Receipt(name, "activate");
                    break;
                default:
                    Console.Error.WriteLine("Usage: --profiles list | show NAME | save NAME | put NAME PATH [--replace] | patch NAME PATH | activate NAME");
                    return 2;
            }
            Console.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
            return 0;
        }
        catch (Exception error) when (IsExpectedFailure(error))
        {
            Console.Error.WriteLine($"Profiles: {error.Message}");
            return 1;
        }
    }

    internal static bool IsExpectedFailure(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException;

    internal string[] List()
    {
        var names = Entries().Where(path => (File.GetAttributes(path) & NonRegular) == 0)
            .Select(path => Path.GetFileNameWithoutExtension(path)).Order(Names).ToArray();
        if (names.Distinct(Names).Count() != names.Length)
            throw new InvalidDataException("The profiles folder contains ambiguous names that differ only by case.");
        return names;
    }

    internal AmbientLayout Load(string name) => ReadSnapshot(PathFor(name));

    internal void Save(string name, AmbientLayout snapshot, bool replace = false)
    {
        CheckName(name);
        ValidateSnapshot(snapshot);
        using var gate = LockWrites();
        var path = PathFor(name);
        if (!replace && File.Exists(path))
            throw new IOException($"Profile '{name}' already exists. Use explicit replacement to overwrite it.");
        WriteSnapshot(path, snapshot, replace);
    }

    private void Activate(string name, string appMutexName)
    {
        CheckName(name);
        using var gate = LockWrites();
        var snapshot = Load(name);
        _ = WithWorkingWriter(rootPath, () =>
        {
            PreserveWorkingLifecycle(snapshot);
            WriteSnapshot(LayoutPath, snapshot, replace: true);
            return true;
        }, () => throw new InvalidOperationException("Desktop Ambient is running; load the profile in the app or close it first."), appMutexName);
    }

    // Called while the application or activator owns the working layout.
    internal void PreserveWorkingLifecycle(AmbientLayout snapshot)
    {
        var path = LayoutPath;
        RequireRegularIfPresent(path);
        snapshot.StartLightsOnOpen = snapshot.StartInTrayAtLogin = snapshot.TurnOffLightsOnShutdown = false;
        if (!File.Exists(path)) return;
        using var current = ReadJson(path);
        var json = current.RootElement;
        if (json.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Cannot preserve startup settings from a non-object working layout.");
        snapshot.StartLightsOnOpen = ExistingFlag(json, nameof(AmbientLayout.StartLightsOnOpen));
        snapshot.StartInTrayAtLogin = ExistingFlag(json, nameof(AmbientLayout.StartInTrayAtLogin));
        snapshot.TurnOffLightsOnShutdown = ExistingFlag(json, nameof(AmbientLayout.TurnOffLightsOnShutdown));
    }

    private static bool ExistingFlag(JsonElement json, string name)
    {
        if (!json.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException($"Cannot preserve invalid {name} from the working layout.");
        return value.GetBoolean();
    }

    private void Patch(string name, string input)
    {
        CheckName(name);
        using var patch = ReadJson(input);
        using var gate = LockWrites();
        var path = PathFor(name);
        var snapshot = ReadSnapshot(path);
        foreach (var field in Fields(patch.RootElement, "Patch"))
        {
            var value = field.Value;
            switch (field.Name)
            {
                case nameof(AmbientLayout.Brightness): snapshot.Brightness = Integer(value, field.Name); break;
                case nameof(AmbientLayout.Saturation): snapshot.Saturation = Integer(value, field.Name); break;
                case nameof(AmbientLayout.Lift): snapshot.Lift = Integer(value, field.Name); break;
                case nameof(AmbientLayout.Contrast): snapshot.Contrast = Integer(value, field.Name); break;
                case nameof(AmbientLayout.Vibrance): snapshot.Vibrance = Integer(value, field.Name); break;
                case nameof(AmbientLayout.HueShiftDegrees): snapshot.HueShiftDegrees = Integer(value, field.Name); break;
                case nameof(AmbientLayout.PixelBlockSize): snapshot.PixelBlockSize = Integer(value, field.Name); break;
                case nameof(AmbientLayout.Smoothing): snapshot.Smoothing = Integer(value, field.Name); break;
                case nameof(AmbientLayout.CaptureFps): snapshot.CaptureFps = Integer(value, field.Name); break;
                case nameof(AmbientLayout.RamBalance): snapshot.RamBalance = Gains(value, field.Name); break;
                case nameof(AmbientLayout.RamWhiteBalance):
                    snapshot.RamWhiteBalance = value.ValueKind == JsonValueKind.Null ? null : Gains(value, field.Name);
                    break;
                case nameof(AmbientLayout.Groups): ApplyGroupEdits(snapshot, value); break;
                default: throw UnknownField("Patch", field.Name);
            }
        }
        ValidateSnapshot(snapshot);
        WriteSnapshot(path, snapshot, replace: true);
    }

    private static void ApplyGroupEdits(AmbientLayout snapshot, JsonElement edits)
    {
        if (edits.ValueKind != JsonValueKind.Array || edits.GetArrayLength() == 0)
            throw new InvalidDataException("Groups must be a non-empty array of edits by exact Id.");
        var groups = snapshot.Groups.ToDictionary(group => group.Id, StringComparer.Ordinal);
        var edited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in edits.EnumerateArray())
        {
            var fields = Fields(item, "Group edit");
            if (!item.TryGetProperty(nameof(LightGroup.Id), out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { } key || string.IsNullOrWhiteSpace(key))
                throw new InvalidDataException("Each group edit requires a non-empty string Id.");
            if (!edited.Add(key)) throw new InvalidDataException($"Multiple edits for light group Id '{key}'.");
            if (!groups.TryGetValue(key, out var group)) throw new InvalidDataException($"Unknown exact light group Id '{key}'.");
            var changed = false;
            foreach (var field in fields)
            {
                switch (field.Name)
                {
                    case nameof(LightGroup.Id): continue;
                    case nameof(LightGroup.Enabled):
                        if (field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new InvalidDataException("Enabled must be a boolean.");
                        group.Enabled = field.Value.GetBoolean();
                        break;
                    case nameof(LightGroup.Position): group.Position = ApplyPositionEdit(group.Position, field.Value); break;
                    default: throw UnknownField("Group edit", field.Name);
                }
                changed = true;
            }
            if (!changed) throw new InvalidDataException($"No edits for light group Id '{key}'.");
        }
    }

    private static Position? ApplyPositionEdit(Position? position, JsonElement edit)
    {
        if (edit.ValueKind == JsonValueKind.Null) return null;
        var x = position?.X;
        var y = position?.Y;
        var scaleX = position?.ScaleX;
        var scaleY = position?.ScaleY;
        var brightness = position?.Brightness ?? 100;
        var turns = position?.QuarterTurns ?? 0;
        foreach (var field in Fields(edit, "Position"))
            switch (field.Name)
            {
                case nameof(Position.X): x = FiniteNumber(field); break;
                case nameof(Position.Y): y = FiniteNumber(field); break;
                case nameof(Position.ScaleX): scaleX = FiniteNumber(field); break;
                case nameof(Position.ScaleY): scaleY = FiniteNumber(field); break;
                case nameof(Position.Brightness): brightness = FiniteNumber(field); break;
                case nameof(Position.QuarterTurns): turns = Integer(field.Value, field.Name); break;
                default: throw UnknownField("Position", field.Name);
            }
        if (x is null || y is null || scaleX is null || scaleY is null)
            throw new InvalidDataException("An unplaced group needs all of Position.X, Y, ScaleX, and ScaleY.");
        return new Position(x.Value, y.Value, scaleX.Value, scaleY.Value, brightness, turns);
    }

    private static RamColourBalance Gains(JsonElement edit, string context)
    {
        foreach (var field in Fields(edit, context))
            if (field.Name is not (nameof(RamColourBalance.Red) or nameof(RamColourBalance.Green) or nameof(RamColourBalance.Blue)))
                throw UnknownField(context, field.Name);
        if (!edit.TryGetProperty(nameof(RamColourBalance.Red), out var red) ||
            !edit.TryGetProperty(nameof(RamColourBalance.Green), out var green) ||
            !edit.TryGetProperty(nameof(RamColourBalance.Blue), out var blue))
            throw new InvalidDataException($"{context} requires Red, Green, and Blue.");
        return new(Integer(red, context + ".Red"), Integer(green, context + ".Green"), Integer(blue, context + ".Blue"));
    }

    private static JsonElement.ObjectEnumerator Fields(JsonElement json, string context)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.EnumerateObject().MoveNext())
            throw new InvalidDataException($"{context} must be a non-empty object.");
        return json.EnumerateObject();
    }

    private static int Integer(JsonElement json, string field) =>
        json.ValueKind == JsonValueKind.Number && json.TryGetInt32(out var value) ? value :
            throw new InvalidDataException($"{field} must be an integer.");

    private static float FiniteNumber(JsonProperty field) =>
        field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetSingle(out var value) && float.IsFinite(value) ? value :
            throw new InvalidDataException($"Position.{field.Name} must be a finite number.");

    private static InvalidDataException UnknownField(string context, string name) =>
        new($"Unknown {context} field '{name}'.");

    private string PathFor(string name)
    {
        CheckName(name);
        var filename = name + ".json";
        var matches = Entries().Where(path => Names.Equals(Path.GetFileName(path), filename)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidDataException($"Profile '{name}' is ambiguous; multiple files differ only by case.");
        var path = matches.Length == 1 ? matches[0] : Path.Combine(ProfilesPath, filename);
        RequireRegularIfPresent(path);
        return path;
    }

    private IEnumerable<string> Entries()
    {
        var folder = ProfilesPath;
        if (AttributesIfPresent(folder) is not { } attributes) return [];
        if ((attributes & NonRegular) != FileAttributes.Directory)
            throw new IOException("Profiles must be stored in a regular directory, not a link.");
        return Directory.EnumerateFileSystemEntries(folder).Where(path =>
            Names.Equals(Path.GetExtension(path), ".json") && IsSafeName(Path.GetFileNameWithoutExtension(path)));
    }

    private static void CheckName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!IsSafeName(name))
            throw new ArgumentException("Profile names must be 1–64 ASCII letters, digits, spaces, hyphens or underscores; " +
                "start and end with a letter or digit, and must not be a DOS device name.");
    }

    private static bool IsSafeName(string name)
    {
        if (name.Length is < 1 or > MaxNameLength || !char.IsAsciiLetterOrDigit(name[0]) ||
            !char.IsAsciiLetterOrDigit(name[^1]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-' or '_'))) return false;
        var upper = name.ToUpperInvariant();
        return upper is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(upper.Length == 4 && char.IsAsciiDigit(upper[3]) && (upper[..3] is "COM" or "LPT"));
    }

    private const FileAttributes NonRegular = FileAttributes.Directory | FileAttributes.ReparsePoint;

    private static FileAttributes? AttributesIfPresent(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void RequireRegularIfPresent(string path)
    {
        if (AttributesIfPresent(path) is { } attributes && (attributes & NonRegular) != 0)
            throw new IOException($"'{path}' must be a regular file, not a directory or link.");
    }

    private FileStream LockWrites()
    {
        var folder = ProfilesPath;
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder) & NonRegular) != FileAttributes.Directory)
            throw new IOException("Profiles must be stored in a regular directory, not a link.");
        // Keep the lock file: unlinking it could let two writers lock different file instances.
        var lockPath = Path.Combine(folder, ".write.lock");
        RequireRegularIfPresent(lockPath);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2))
            { Thread.Sleep(25); }
        }
    }

    private static AmbientLayout ReadSnapshot(string path)
    {
        using var document = ReadJson(path);
        var json = document.RootElement;
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(nameof(AmbientLayout.Groups), out var groups) ||
            groups.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("A layout snapshot must be an object with a Groups array.");
        var snapshot = json.Deserialize<AmbientLayout>(JsonOptions) ?? throw new InvalidDataException("Layout is empty.");
        ValidateSnapshot(snapshot);
        return snapshot;
    }

    private static JsonDocument ReadJson(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        var document = JsonDocument.Parse(reader.ReadToEnd());
        try { RejectDuplicateProperties(document.RootElement); return document; }
        catch { document.Dispose(); throw; }
    }

    private static void RejectDuplicateProperties(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.Array)
            foreach (var item in json.EnumerateArray()) RejectDuplicateProperties(item);
        if (json.ValueKind != JsonValueKind.Object) return;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
        {
            if (!keys.Add(property.Name)) throw new InvalidDataException($"Duplicate JSON property '{property.Name}'.");
            RejectDuplicateProperties(property.Value);
        }
    }

    private static void ValidateSnapshot(AmbientLayout snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Groups is null || snapshot.Notes is null || snapshot.Notes.Any(note => note is null))
            throw new InvalidDataException("Groups and Notes must be non-null arrays without null items.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in snapshot.Groups)
        {
            if (group is null || string.IsNullOrWhiteSpace(group.Id) || group.Name is null ||
                string.IsNullOrWhiteSpace(group.Device) || string.IsNullOrWhiteSpace(group.Zone) ||
                group.WireMap is null || group.Points is null || group.Points.Any(point => point is null))
                throw new InvalidDataException("Each light group needs an Id, Device, Zone, Points and WireMap.");
            if (!ids.Add(group.Id)) throw new InvalidDataException($"Duplicate light group Id '{group.Id}'.");
            if (group.Position is { } position && (!float.IsFinite(position.Brightness) ||
                !float.IsFinite(group.Bounds.Right) || !float.IsFinite(group.Bounds.Bottom)))
                throw new InvalidDataException($"Invalid placement for light group '{group.Id}'.");
        }
        snapshot.Validate();
    }

    private static void WriteSnapshot(string path, AmbientLayout snapshot, bool replace)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                JsonSerializer.Serialize(file, snapshot, JsonOptions);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: replace);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}

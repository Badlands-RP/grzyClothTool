using System.Text.Json;
using System.Text.Json.Nodes;
using MessagePack;

namespace grzyClothTool.Shared;

/// <summary>Reads DCT save version 5 as data only; never uses typeless deserialization.</summary>
public sealed class DurtyProjectConverter
{
    private const int SizeLimit = 64 * 1024 * 1024;
    public JsonObject Source { get; }
    public string Name => Text(Source, "ProjectName");
    public JsonArray Clothes => Source["ClothData"]!.AsArray();
    public int TextureCount => Clothes.Sum(d => d!["Textures"]!.AsArray().Count);
    public List<string> Warnings { get; } = [];
    public Dictionary<string, string> Assets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> MissingAssets { get; } = [];

    public DurtyProjectConverter(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > SizeLimit) throw new InvalidDataException("Durty project exceeds the 64 MB import limit.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        var options = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.Lz4BlockArray)
            .WithSecurity(MessagePackSecurity.UntrustedData.WithMaximumDecompressedSize(SizeLimit));
        Source = JsonNode.Parse(MessagePackSerializer.ConvertToJson(bytes, options))?.AsObject()
            ?? throw new InvalidDataException("The file is not a Durty project.");
        if (Number(Source, "SaveVersion") != 5 || Source["ClothData"] is not JsonArray)
            throw new InvalidDataException("This importer supports Durty project save version 5. Export other versions as a FiveM resource and use Open Addon.");
    }

    public IEnumerable<string> SuggestedAssetFolders(string projectPath)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        yield return Path.Combine(parent, "data");
        // Project names are untrusted and cannot be used as arbitrary paths.
        var safeName = Path.GetFileNameWithoutExtension(projectPath);
        yield return Path.Combine(parent, "clothproject_" + safeName, "data");
        var original = Text(Source, "TargetBuildOutputPath");
        if (Path.IsPathFullyQualified(original) && !original.StartsWith(@"\\"))
            yield return Path.Combine(original, "data");
    }

    /// <summary>Preflight and convert without changing the current project or writing files.</summary>
    public JsonObject Prepare(string assetFolder, string projectName)
    {
        Warnings.Clear(); Assets.Clear(); MissingAssets.Clear();
        Warnings.Add("One-way conversion. DCT build, shop, creator, validation and export settings are not applied. The original project is retained as durty-source.dctproj; review grzy build settings before building.");
        if (Source["DecorationData"]?.AsArray().Count > 0 || Source["FacialoverlayData"]?.AsArray().Count > 0)
            throw new InvalidDataException("This project contains tattoos or facial overlays, which this clothing importer cannot convert.");
        var converted = new JsonArray();
        foreach (var group in Clothes.Select(d => d!.AsObject()).GroupBy(d =>
                     (Gender: Number(d, "TargetGender"), Kind: Number(d, "ClothType"), Type: Number(d, "DrawableType"))))
        {
            if (group.Key.Gender is not (0 or 1) || group.Key.Kind is not (0 or 1))
                throw new InvalidDataException("Unsupported gender or cloth type in Durty project.");
            var prop = group.Key.Kind == 1;
            // Only the head-prop enum mapping is verified against a version 5 project.
            // Other prop enum values must not be guessed from GTA's sparse prop slot IDs.
            if (prop && group.Key.Type != 12)
                throw new InvalidDataException("This importer currently supports head props only. Import other prop types from a built FiveM resource using Open Addon.");
            var type = prop ? 0 : group.Key.Type;
            if (type < 0 || type > (prop ? 12 : 11)) throw new InvalidDataException("Unsupported drawable type.");
            var ordered = group.OrderBy(d => Number(d, "Position")).ToList();
            if (ordered.Where((d, i) => Number(d, "Position") != i).Any())
                Warnings.Add($"{(prop ? "Prop" : "Component")} {type}: gaps/duplicate positions normalized to consecutive slots, retaining source order for ties. Game drawable IDs may change.");
            for (var i = 0; i < ordered.Count; i++)
            {
                var d = ordered[i];
                var label = Text(d, "Name") + " / " + Text(d, "Id");
                if (Bool(d, "IsDummy")) throw new InvalidDataException($"{label}: dummy models are not supported by this importer yet.");
                var skin = Number(d, "DrawableSkinType");
                if (skin is not (0 or 1)) throw new InvalidDataException($"{label}: unsupported skin type.");
                var textures = new JsonArray();
                var sourceTextures = d["Textures"]!.AsArray().Select(t => t!.AsObject()).OrderBy(t => Number(t, "Position")).ToList();
                if (sourceTextures.Count > 26) throw new InvalidDataException($"{label}: more than 26 textures cannot be converted safely.");
                for (var t = 0; t < sourceTextures.Count; t++)
                {
                    var texture = sourceTextures[t];
                    if (Bool(texture, "IsDummy")) throw new InvalidDataException($"{label}: dummy textures are not supported by this importer yet.");
                    if (Number(texture, "Position") != t) Warnings.Add($"{label}: texture slot {Number(texture, "Position")} remapped to {t}.");
                    if (!string.IsNullOrEmpty(Text(texture, "FirstPersonTimeCycleModifier"))) Warnings.Add($"{label}: texture timecycle modifier is not converted.");
                    textures.Add(new JsonObject
                    {
                        ["Id"] = ValidId(texture), ["FilePath"] = Asset(Text(texture, "FilePath"), ".ytd", assetFolder),
                        ["TypeNumeric"] = type, ["Number"] = i, ["TxtNumber"] = t, ["HasSkin"] = skin == 1,
                        ["IsProp"] = prop, ["DisplayName"] = Text(texture, "OriginalFileName")
                    });
                }
                var componentOptions = d["PedComponentOptions"];
                var propOptions = d["PedPropOptions"];
                var componentFlags = d["PedComponentFlags"];
                if (Number(d, "AudioPreset") != 0) Warnings.Add($"{label}: audio preset was reset to none.");
                foreach (var key in new[] { "AlternationModelFilePathTwo", "AlternationModelFilePathThree" })
                    if (!string.IsNullOrEmpty(Text(d, key))) Warnings.Add($"{label}: {key} is not converted.");
                if (Number(componentOptions, "Flags") != 0 || Number(propOptions, "PropFlags") != 0
                    || Bool(componentOptions, "CutHairs") || Bool(componentOptions, "HoodieHars")
                    || Bool(propOptions, "CutHairs") || Bool(propOptions, "RemoveHatInVehicle")
                    || Bool(propOptions, "IsMotorcycleHelmet") || Bool(propOptions, "IsBulletproofHelmet") || Bool(propOptions, "IsAirplaneHat")
                    || !string.IsNullOrEmpty(Text((prop ? propOptions : componentOptions)?["FirstPersonData"], "FpsPropModel"))
                    || Bool((prop ? propOptions : componentOptions)?["FirstPersonData"], "PutOnTakeOffAnimEnabled"))
                    Warnings.Add($"{label}: additional behaviour/first-person options require manual review; not converted.");
                converted.Add(new JsonObject
                {
                    ["Id"] = ValidId(d), ["FilePath"] = Asset(Text(d, "MainPath"), ".ydd", assetFolder),
                    ["Sex"] = group.Key.Gender == 1 ? 0 : 1, ["IsProp"] = prop, ["TypeNumeric"] = type,
                    ["Number"] = i, ["HasSkin"] = skin == 1, ["DisplayName"] = Text(d, "Name"), ["Textures"] = textures,
                    ["FirstPersonPath"] = OptionalAsset(Text(d, "FirstPersonModelFilePath"), ".ydd", assetFolder),
                    ["ClothPhysicsPath"] = OptionalAsset(Text(d, "MeshPhysicsFilePath"), ".yld", assetFolder),
                    ["EnableHighHeels"] = !prop && type == 6 && Bool(componentFlags, "Flag5"),
                    ["HighHeelsValue"] = Float(componentFlags, "HighHeelHeight", 1),
                    ["EnableHairScale"] = prop && Bool(propOptions, "CustomCutHairs"),
                    // DCT stores the signed expression offset; grzy stores its positive magnitude.
                    ["HairScaleValue"] = Math.Abs(Float(propOptions, "HairCutValue", -0.5f)),
                    ["HidesHair"] = Bool(prop ? propOptions : componentOptions, "HideHairs"), ["Audio"] = "none"
                });
            }
        }
        return new JsonObject { ["ProjectName"] = projectName, ["IsExternalProject"] = false,
            ["Addons"] = new JsonArray(new JsonObject { ["Name"] = Name, ["Drawables"] = converted }),
            ["Groups"] = new JsonArray(), ["Tags"] = new JsonArray() };
    }

    private string? OptionalAsset(string value, string extension, string root) => string.IsNullOrEmpty(value) ? null : Asset(value, extension, root);

    private string Asset(string value, string extension, string root)
    {
        // DCT version 5 stores GUID filenames inside data. Do not follow paths from a foreign project.
        if (string.IsNullOrWhiteSpace(value) || value != Path.GetFileName(value) || value.Contains('\\') || value.Contains('/')
            || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !Path.GetExtension(value).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported asset reference: {value}. Expected a {extension} filename in the data folder.");
        var path = Path.Combine(Path.GetFullPath(root), value);
        if (!File.Exists(path)) { if (!MissingAssets.Contains(value)) MissingAssets.Add(value); }
        else Assets[value] = path;
        return value;
    }

    public void WriteProject(JsonObject project, string destination, string sourcePath)
    {
        if (MissingAssets.Count != 0) throw new InvalidOperationException($"Cannot convert: {MissingAssets.Count} asset files are missing.");
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("The destination already exists. Choose a new project name.");
        var staging = destination + ".import-" + Guid.NewGuid().ToString("N");
        // All writes stay in a new sibling folder; the current project and source remain intact on failure.
        Directory.CreateDirectory(Path.Combine(staging, "project_assets"));
        try
        {
            foreach (var asset in Assets) File.Copy(asset.Value, Path.Combine(staging, "project_assets", asset.Key));
            File.Copy(sourcePath, Path.Combine(staging, "durty-source.dctproj"));
            File.WriteAllText(Path.Combine(staging, "durty-import-report.txt"),
                $"Imported {Clothes.Count} drawables and {TextureCount} textures.\n\n" + string.Join("\n", Warnings));
            File.WriteAllText(Path.Combine(staging, "autosave.json"), project.ToJsonString());
            Directory.Move(staging, destination);
        }
        catch (Exception ex)
        {
            // Keep partial files for diagnosis; never expose an incomplete autosave as a finished project.
            throw new IOException($"Conversion failed: {ex.Message}. Partial files are in {staging}; the original project is unchanged.", ex);
        }
    }

    private static string ValidId(JsonNode n) => Guid.TryParse(Text(n, "Id"), out var id) ? id.ToString() : throw new InvalidDataException("Invalid item ID.");
    private static string Text(JsonNode? n, string key) => n?[key]?.GetValue<string>() ?? "";
    private static int Number(JsonNode? n, string key) => n?[key]?.GetValue<int>() ?? 0;
    private static bool Bool(JsonNode? n, string key) => n?[key]?.GetValue<bool>() ?? false;
    private static float Float(JsonNode? n, string key, float fallback) => n?[key]?.GetValue<float>() ?? fallback;
}

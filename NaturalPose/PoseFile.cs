using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace NaturalPose;

public readonly record struct PoseFileBone(Vector3 Position, Quaternion Rotation, Vector3 Scale);

/// <summary>A pose to load into the engine on its next frame.</summary>
public sealed record LoadRequest(Dictionary<string, PoseFileBone> Bones, bool BodyOnly, bool IncludeHips);

/// <summary>
/// Brio's .pose files: JSON with every bone's model-space position, rotation and scale written as
/// "x, y, z" text. Reading and writing the same layout keeps files interchangeable with Brio.
/// </summary>
public static class PoseFile
{
    public const string Extension = ".pose";

    // Brio's bone groups that a load can leave out (Resources/Data/BoneCategories.json in Brio).
    private static readonly Dictionary<string, string[]> Categories = new()
    {
        ["hair"] = ["j_ex_h", "j_kami_", "j_ex_met_va"],
        ["head"] = ["j_kao", "j_f_face"],
        ["face"] = ["j_f_miken_01_l", "j_f_miken_01_r", "j_f_miken_02_l", "j_f_miken_02_r", "j_f_mmayu_l", "j_f_mmayu_r", "j_f_mayu_l", "j_f_mayu_r",
                    "j_f_dhoho_l", "j_f_shoho_l", "j_f_dhoho_r", "j_f_shoho_r", "j_f_dmemoto_r", "j_f_dmemoto_l", "j_f_hoho_r", "j_f_hoho_l",
                    "j_f_uhana", "j_f_dmiken_l", "j_f_dmiken_r", "j_f_hana_l", "j_f_hana_r"],
        ["eyes"] = ["j_f_eye_l", "j_f_eye_r", "j_f_eyepuru_l", "j_f_eyepuru_r", "j_f_mabdn_01_l", "j_f_mabdn_02out_l", "j_f_mabdn_03in_l",
                    "j_f_mabdn_01_r", "j_f_mabdn_02out_r", "j_f_mabdn_03in_r", "j_f_mabup_01_l", "j_f_mabup_02out_l", "j_f_mabup_03in_l",
                    "j_f_mabup_01_r", "j_f_mabup_02out_r", "j_f_mabup_03in_r", "j_f_mab_l", "j_f_mab_r"],
        ["lips"] = ["j_f_dmlip_01_l", "j_f_dmlip_02_l", "j_f_umlip_01_l", "j_f_umlip_02_l", "j_f_dmlip_01_r", "j_f_dmlip_02_r", "j_f_umlip_01_r",
                    "j_f_umlip_02_r", "j_f_dlip_01_r", "j_f_dlip_02_r", "j_f_ulip_01_r", "j_f_ulip_02_r", "j_f_dlip_01_l", "j_f_dlip_02_l",
                    "j_f_ulip_01_l", "j_f_ulip_02_l", "j_f_uslip_l", "j_f_uslip_r", "j_f_dslip_l", "j_f_dslip_r"],
        ["jaw"] = ["j_f_ago", "j_f_dago", "j_f_bero_01", "j_f_bero_02", "j_f_bero_03", "j_f_hagukidn", "j_f_hagukiup"],
        ["ears"] = ["n_ear_a_", "n_ear_b_", "n_ear_", "j_mimi", "j_zer"],
        ["weapon"] = ["n_buki_", "j_buki"],
        ["ex"] = ["j_f_noanim_ago", "J_f_eyeprm_01_", "j_f_eyeprm_02_", "j_f_irisprm_", "j_f_noanim_eyesize_", "j_f_eyeprmroll_r"],
        ["legacy"] = ["j_ago", "j_f_dmab_", "j_f_umab_", "j_f_memoto", "j_f_miken_r", "j_f_miken_l", "j_f_ulip_b", "j_f_lip_l", "j_f_lip_r",
                      "j_f_dlip_b", "j_f_dlip_a", "j_f_ulip_a"],
    };

    // Brio's default pose import leaves out weapons and "ex" bones; its body-only import also the head and face.
    private static readonly HashSet<string> SkipDefault = ["weapon", "ex"];
    private static readonly HashSet<string> SkipBody = ["weapon", "ex", "ears", "hair", "face", "eyes", "lips", "jaw", "head", "legacy"];

    /// <summary>Whether a load should set this bone, following Brio's import rules.</summary>
    public static bool Loads(string bone, bool bodyOnly)
    {
        if (bone.StartsWith("n_throw"))
            return false;
        var skip = bodyOnly ? SkipBody : SkipDefault;
        foreach (var (category, prefixes) in Categories)
            if (skip.Contains(category))
                foreach (var prefix in prefixes)
                    if (bone.StartsWith(prefix))
                        return false;
        return true;
    }

    public static Dictionary<string, PoseFileBone> Read(string path)
    {
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        using var doc = JsonDocument.Parse(File.ReadAllText(path), options);
        if (!doc.RootElement.TryGetProperty("Bones", out var bones) || bones.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("This isn't a Brio pose file (it has no bones).");

        var result = new Dictionary<string, PoseFileBone>();
        foreach (var bone in bones.EnumerateObject())
        {
            if (bone.Value.ValueKind != JsonValueKind.Object || !bone.Value.TryGetProperty("Rotation", out var rot))
                continue;
            var r = Floats(rot, 4);
            if (r == null)
                continue;
            var p = bone.Value.TryGetProperty("Position", out var pos) ? Floats(pos, 3) : null;
            var s = bone.Value.TryGetProperty("Scale", out var scale) ? Floats(scale, 3) : null;
            result[bone.Name] = new PoseFileBone(
                p != null ? new Vector3(p[0], p[1], p[2]) : Vector3.Zero,
                Quaternion.Normalize(new Quaternion(r[0], r[1], r[2], r[3])),
                s != null ? new Vector3(s[0], s[1], s[2]) : Vector3.One);
        }
        if (result.Count == 0)
            throw new InvalidDataException("This pose file has no bones in it.");
        return result;
    }

    private static float[]? Floats(JsonElement e, int count)
    {
        if (e.ValueKind != JsonValueKind.String)
            return null;
        var parts = e.GetString()!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != count)
            return null;
        var values = new float[count];
        for (var i = 0; i < count; i++)
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                return null;
        return values;
    }

    private static string Text(Vector3 v) => string.Join(", ", F(v.X), F(v.Y), F(v.Z));
    private static string Text(Quaternion q) => string.Join(", ", F(q.X), F(q.Y), F(q.Z), F(q.W));
    private static string F(float f) => f.ToString(CultureInfo.InvariantCulture);

    private static void WriteBone(Utf8JsonWriter w, string name, Vector3 pos, Quaternion rot, Vector3 scale)
    {
        w.WriteStartObject(name);
        w.WriteString("Position", Text(pos));
        w.WriteString("Rotation", Text(rot));
        w.WriteString("Scale", Text(scale));
        w.WriteEndObject();
    }

    /// <summary>Writes a Brio pose file (version 3) for the given model-space bones and the actor's world transform.</summary>
    public static void Write(string path, IReadOnlyList<(string Name, PoseFileBone Bone)> bones,
                             PoseFileBone model, string? gameVersion)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("FileExtension", Extension);
            w.WriteNumber("FileVersion", 3);
            w.WriteString("TypeName", "Brio Pose");
            w.WriteNumber("ModelId", 0);
            w.WriteNull("RaceSexId");
            w.WriteNull("FaceID");
            if (gameVersion != null)
                w.WriteString("GameVersion", gameVersion);
            // Natural Pose doesn't move the actor, so there's no model change to carry.
            WriteBone(w, "ModelDifference", Vector3.Zero, Quaternion.Identity, Vector3.Zero);
            WriteBone(w, "ModelAbsoluteValues", model.Position, model.Rotation, model.Scale);
            w.WriteStartObject("Bones");
            foreach (var (name, bone) in bones)
                WriteBone(w, name, bone.Position, bone.Rotation, bone.Scale);
            w.WriteEndObject();
            foreach (var empty in new[] { "MainHand", "OffHand", "Prop", "Ornament" })
            {
                w.WriteStartObject(empty);
                w.WriteEndObject();
            }
            w.WriteString("Position", Text(model.Position));
            w.WriteString("Rotation", Text(model.Rotation));
            w.WriteString("Scale", Text(model.Scale));
            w.WriteNull("Author");
            w.WriteNull("Description");
            w.WriteNull("Version");
            w.WriteNull("Base64Image");
            w.WriteNull("Tags");
            w.WriteEndObject();
        }
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, Encoding.UTF8.GetString(stream.ToArray()));
    }

    /// <summary>Where the file picker opens: the last folder used, else Brio's pose library, else Documents.</summary>
    public static string StartFolder(string? last)
    {
        if (!string.IsNullOrEmpty(last) && Directory.Exists(last))
            return last;
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var brio = Path.Combine(documents, "Brio", "Poses");
        return Directory.Exists(brio) ? brio : documents;
    }
}

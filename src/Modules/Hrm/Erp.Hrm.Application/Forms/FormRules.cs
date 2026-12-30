using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Forms;

/// <summary>The fixed block kinds of the form designer (slice S1.48 Build item 2; minimal: no conditional logic, no scripting).</summary>
public static class FormBlockKinds
{
    public const string Section = "section";
    public const string Text = "text";
    public const string LongText = "long_text";
    public const string Choice = "choice";
    public const string MultiChoice = "multi_choice";
    public const string YesNo = "yes_no";
    public const string Number = "number";
    public const string Rating = "rating";
    public const string Competency = "competency";

    public static readonly IReadOnlyList<string> All = [Section, Text, LongText, Choice, MultiChoice, YesNo, Number, Rating, Competency];
}

/// <summary>The roles a form section may be shown to and answered by (slice Q3). A caller holds one or more of them for a given response.</summary>
public static class FormRoles
{
    public const string Employee = "employee";
    public const string Manager = "manager";
    public const string Hr = "hr";

    public static readonly IReadOnlyList<string> All = [Employee, Manager, Hr];
}

/// <summary>Purposes of a form a rule of the product asks for.</summary>
public static class FormPurposes
{
    /// <summary>The form the probation policy may name (G30).</summary>
    public const string ProbationReview = "probation_review";
}

/// <summary>A named rating scale of the customer (no default scales exist: AS-4). Whole steps from <see cref="Min"/> to <see cref="Max"/>.</summary>
public sealed record FormScale(string Code, IReadOnlyDictionary<string, string> Name, int Min, int Max);

/// <summary>One option of a choice block.</summary>
public sealed record FormOption(string Code, IReadOnlyDictionary<string, string> Label);

/// <summary>One block of a form version. <see cref="Access"/> is read from a section and inherited by the blocks that follow it.</summary>
public sealed record FormBlock(
    string Id,
    string Kind,
    IReadOnlyDictionary<string, string> Label,
    IReadOnlyDictionary<string, string> Help,
    bool Mandatory,
    IReadOnlyList<string> Access,
    string? Scale,
    decimal? Weight,
    decimal? Min,
    decimal? Max,
    IReadOnlyList<FormOption> Options);

/// <summary>A parsed form version: its scales and its blocks in order.</summary>
public sealed record FormSchemaDocument(IReadOnlyList<FormScale> Scales, IReadOnlyList<FormBlock> Blocks);

/// <summary>An error of a form schema or of an answer: where (a block id or path) and the message key.</summary>
public sealed record FormIssue(string Path, string Key);

public static class FormIssues
{
    public const string SchemaShape = "errors.hrm.form.schema_shape";
    public const string BlockKind = "errors.hrm.form.block_kind";
    public const string BlockId = "errors.hrm.form.block_id";
    public const string BlockIdTaken = "errors.hrm.form.block_id_taken";
    public const string LabelRequired = "errors.hrm.form.label_required";
    public const string AccessInvalid = "errors.hrm.form.access_invalid";
    public const string ScaleUnknown = "errors.hrm.form.scale_unknown";
    public const string ScaleInvalid = "errors.hrm.form.scale_invalid";
    public const string ScaleRequired = "errors.hrm.form.scale_required";
    public const string OptionsRequired = "errors.hrm.form.options_required";
    public const string RangeInvalid = "errors.hrm.form.range_invalid";
    public const string WeightInvalid = "errors.hrm.form.weight_invalid";
    public const string NoBlocks = "errors.hrm.form.no_blocks";
    public const string Mandatory = "errors.hrm.form.answer_mandatory";
    public const string WrongType = "errors.hrm.form.answer_type";
    public const string OutOfRange = "errors.hrm.form.answer_range";
    public const string NotAnOption = "errors.hrm.form.answer_option";
    public const string UnknownBlock = "errors.hrm.form.answer_unknown_block";
    public const string TooLong = "errors.hrm.form.answer_too_long";
}

/// <summary>
/// The pure rules of the form designer (slice S1.48 Build items 1 to 3; FR-HRM-PRF-03, FR-HRM-ONB-12): reading and checking a version's schema document, which blocks a role may see,
/// checking a set of answers (types and ranges always, mandatory blocks on submit), and the weighted score in decimal. No clock, no database.
/// </summary>
public static class FormRules
{
    public const int LabelLength = 500;
    public const int TextLength = 500;
    public const int LongTextLength = 8000;
    public const int MaxBlocks = 300;

    /// <summary>The weighted score: the sum of rating times weight over the weight of the competencies answered, rounded to four places (null when no weighted competency was rated).</summary>
    public static decimal? Score(FormSchemaDocument schema, IReadOnlyCollection<string> roles, JsonElement answers)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(roles);
        decimal total = 0m;
        decimal weights = 0m;
        foreach (var block in Visible(schema, roles))
        {
            if (block.Kind != FormBlockKinds.Competency || block.Weight is not { } weight || weight <= 0m)
            {
                continue;
            }

            if (RatingOf(answers, block) is { } rating)
            {
                total += rating * weight;
                weights += weight;
            }
        }

        return weights == 0m ? null : decimal.Round(total / weights, 4, MidpointRounding.AwayFromZero);
    }

    /// <summary>The blocks a caller holding <paramref name="roles"/> may see and answer: the ones whose section names one of the roles (blocks before the first section are open to every role).</summary>
    public static IReadOnlyList<FormBlock> Visible(FormSchemaDocument schema, IReadOnlyCollection<string> roles)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(roles);
        return [.. schema.Blocks.Where(b => b.Access.Any(roles.Contains))];
    }

    /// <summary>The part HR answers beside the manager (G30): the blocks a section opens to HR and not to the manager.</summary>
    public static FormSchemaDocument HrPart(FormSchemaDocument schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return schema with { Blocks = [.. schema.Blocks.Where(b => b.Access.Contains(FormRoles.Hr) && !b.Access.Contains(FormRoles.Manager))] };
    }

    /// <summary>Whether every required question open to <paramref name="roles"/> has an answer that fits; answers to other roles' questions are left aside.</summary>
    public static bool IsComplete(FormSchemaDocument schema, IReadOnlyCollection<string> roles, JsonElement answers) =>
        CheckAnswers(schema, roles, ReduceAnswers(schema, roles, answers), submit: true).Count == 0;

    /// <summary>Reads and checks a version's schema document. A schema with any issue is never stored.</summary>
    public static (FormSchemaDocument? Schema, IReadOnlyList<FormIssue> Issues) ParseSchema(JsonElement root)
    {
        var issues = new List<FormIssue>();
        if (root.ValueKind != JsonValueKind.Object)
        {
            return (null, [new FormIssue("schema", FormIssues.SchemaShape)]);
        }

        var scales = new List<FormScale>();
        if (root.TryGetProperty("scales", out var scaleList) && scaleList.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in scaleList.EnumerateArray())
            {
                var code = Str(s, "code");
                var min = Int(s, "min");
                var max = Int(s, "max");
                if (string.IsNullOrWhiteSpace(code) || scales.Any(x => x.Code == code) || min is null || max is null || min < 0 || max <= min || max - min > 20)
                {
                    issues.Add(new FormIssue($"scales.{code}", FormIssues.ScaleInvalid));
                    continue;
                }

                var name = Labels(s, "name");
                if (name.Count == 0)
                {
                    issues.Add(new FormIssue($"scales.{code}", FormIssues.LabelRequired));
                    continue;
                }

                scales.Add(new FormScale(code!, name, min.Value, max.Value));
            }
        }

        var blocks = new List<FormBlock>();
        if (!root.TryGetProperty("blocks", out var blockList) || blockList.ValueKind != JsonValueKind.Array || blockList.GetArrayLength() == 0)
        {
            issues.Add(new FormIssue("blocks", FormIssues.NoBlocks));
            return (null, issues);
        }

        if (blockList.GetArrayLength() > MaxBlocks)
        {
            issues.Add(new FormIssue("blocks", FormIssues.SchemaShape));
            return (null, issues);
        }

        IReadOnlyList<string> sectionAccess = FormRoles.All;
        foreach (var b in blockList.EnumerateArray())
        {
            var id = Str(b, "id");
            var path = $"blocks.{id}";
            if (string.IsNullOrWhiteSpace(id) || id.Length > 40 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            {
                issues.Add(new FormIssue("blocks", FormIssues.BlockId));
                continue;
            }

            if (blocks.Any(x => x.Id == id))
            {
                issues.Add(new FormIssue(path, FormIssues.BlockIdTaken));
                continue;
            }

            var kind = Str(b, "kind");
            if (kind is null || !FormBlockKinds.All.Contains(kind))
            {
                issues.Add(new FormIssue(path, FormIssues.BlockKind));
                continue;
            }

            var label = Labels(b, "label");
            if (label.Count == 0 || label.Values.Any(v => v.Length > LabelLength))
            {
                issues.Add(new FormIssue(path, FormIssues.LabelRequired));
            }

            if (kind == FormBlockKinds.Section)
            {
                var access = StrList(b, "access");
                if (access is null || access.Count == 0)
                {
                    access = [.. FormRoles.All];
                }

                if (access.Any(a => !FormRoles.All.Contains(a)))
                {
                    issues.Add(new FormIssue(path, FormIssues.AccessInvalid));
                }
                else
                {
                    sectionAccess = [.. access.Distinct(StringComparer.Ordinal)];
                }
            }

            string? scale = Str(b, "scale");
            if (kind is FormBlockKinds.Rating or FormBlockKinds.Competency)
            {
                if (string.IsNullOrEmpty(scale))
                {
                    issues.Add(new FormIssue(path, FormIssues.ScaleRequired));
                }
                else if (!scales.Any(s => s.Code == scale))
                {
                    issues.Add(new FormIssue(path, FormIssues.ScaleUnknown));
                }
            }

            decimal? weight = null;
            if (kind == FormBlockKinds.Competency && b.TryGetProperty("weight", out var w) && w.ValueKind != JsonValueKind.Null)
            {
                weight = Dec(w);
                if (weight is null or < 0m or > 1000m)
                {
                    issues.Add(new FormIssue(path, FormIssues.WeightInvalid));
                    weight = null;
                }
            }

            decimal? min = null;
            decimal? max = null;
            if (kind == FormBlockKinds.Number)
            {
                min = b.TryGetProperty("min", out var mn) ? Dec(mn) : null;
                max = b.TryGetProperty("max", out var mx) ? Dec(mx) : null;
                if (min is not null && max is not null && min > max)
                {
                    issues.Add(new FormIssue(path, FormIssues.RangeInvalid));
                }
            }

            var options = new List<FormOption>();
            if (kind is FormBlockKinds.Choice or FormBlockKinds.MultiChoice)
            {
                if (b.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in opts.EnumerateArray())
                    {
                        var oc = Str(o, "code");
                        var ol = Labels(o, "label");
                        if (!string.IsNullOrWhiteSpace(oc) && ol.Count > 0 && options.All(x => x.Code != oc))
                        {
                            options.Add(new FormOption(oc, ol));
                        }
                    }
                }

                if (options.Count < 2)
                {
                    issues.Add(new FormIssue(path, FormIssues.OptionsRequired));
                }
            }

            blocks.Add(new FormBlock(id, kind, label, Labels(b, "help"), b.TryGetProperty("mandatory", out var m) && m.ValueKind == JsonValueKind.True,
                sectionAccess, scale, weight, min, max, options));
        }

        return issues.Count > 0 ? (null, issues) : (new FormSchemaDocument(scales, blocks), []);
    }

    /// <summary>
    /// Checks answers against the version for a caller holding <paramref name="roles"/>: an answer to a block the roles may not see is refused as unknown (a hidden section is never written);
    /// every answer must have the block's type and range; on <paramref name="submit"/> each mandatory visible block must be answered.
    /// </summary>
    public static IReadOnlyList<FormIssue> CheckAnswers(FormSchemaDocument schema, IReadOnlyCollection<string> roles, JsonElement answers, bool submit)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(roles);
        var issues = new List<FormIssue>();
        if (answers.ValueKind != JsonValueKind.Object)
        {
            return [new FormIssue("answers", FormIssues.SchemaShape)];
        }

        var visible = Visible(schema, roles).ToDictionary(b => b.Id, StringComparer.Ordinal);
        foreach (var property in answers.EnumerateObject())
        {
            if (!visible.TryGetValue(property.Name, out var block) || block.Kind == FormBlockKinds.Section)
            {
                issues.Add(new FormIssue(property.Name, FormIssues.UnknownBlock));
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            var key = CheckOne(schema, block, property.Value);
            if (key is not null)
            {
                issues.Add(new FormIssue(property.Name, key));
            }
        }

        if (submit)
        {
            foreach (var block in visible.Values.Where(b => b.Mandatory && b.Kind != FormBlockKinds.Section))
            {
                if (!answers.TryGetProperty(block.Id, out var value) || IsEmpty(block, value))
                {
                    issues.Add(new FormIssue(block.Id, FormIssues.Mandatory));
                }
            }
        }

        return issues;
    }

    /// <summary>The answers of a response reduced to the blocks <paramref name="roles"/> may see (what an employee reads of a response with manager sections).</summary>
    public static JsonElement ReduceAnswers(FormSchemaDocument schema, IReadOnlyCollection<string> roles, JsonElement answers)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(roles);
        if (answers.ValueKind != JsonValueKind.Object)
        {
            return JsonSerializer.SerializeToElement(new Dictionary<string, object?>());
        }

        var visible = Visible(schema, roles).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var kept = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in answers.EnumerateObject().Where(p => visible.Contains(p.Name)))
        {
            kept[p.Name] = p.Value.Clone();
        }

        return JsonSerializer.SerializeToElement(kept);
    }

    private static string? CheckOne(FormSchemaDocument schema, FormBlock block, JsonElement value)
    {
        switch (block.Kind)
        {
            case FormBlockKinds.Text:
                return value.ValueKind != JsonValueKind.String ? FormIssues.WrongType : value.GetString()!.Length > TextLength ? FormIssues.TooLong : null;
            case FormBlockKinds.LongText:
                return value.ValueKind != JsonValueKind.String ? FormIssues.WrongType : value.GetString()!.Length > LongTextLength ? FormIssues.TooLong : null;
            case FormBlockKinds.YesNo:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : FormIssues.WrongType;
            case FormBlockKinds.Number:
                if (Dec(value) is not { } number || value.ValueKind != JsonValueKind.Number)
                {
                    return FormIssues.WrongType;
                }

                return (block.Min is { } lo && number < lo) || (block.Max is { } hi && number > hi) ? FormIssues.OutOfRange : null;
            case FormBlockKinds.Choice:
                return value.ValueKind != JsonValueKind.String ? FormIssues.WrongType : block.Options.Any(o => o.Code == value.GetString()) ? null : FormIssues.NotAnOption;
            case FormBlockKinds.MultiChoice:
                if (value.ValueKind != JsonValueKind.Array)
                {
                    return FormIssues.WrongType;
                }

                var picked = value.EnumerateArray().ToList();
                return picked.Any(p => p.ValueKind != JsonValueKind.String) ? FormIssues.WrongType
                    : picked.Any(p => block.Options.All(o => o.Code != p.GetString())) ? FormIssues.NotAnOption : null;
            case FormBlockKinds.Rating:
                return RatingCheck(schema, block, value);
            case FormBlockKinds.Competency:
                // A competency answer is an object: the rating on the named scale and an optional comment.
                if (value.ValueKind != JsonValueKind.Object)
                {
                    return FormIssues.WrongType;
                }

                if (value.TryGetProperty("comment", out var comment) && comment.ValueKind != JsonValueKind.Null)
                {
                    if (comment.ValueKind != JsonValueKind.String)
                    {
                        return FormIssues.WrongType;
                    }

                    if (comment.GetString()!.Length > LongTextLength)
                    {
                        return FormIssues.TooLong;
                    }
                }

                return value.TryGetProperty("rating", out var rating) && rating.ValueKind != JsonValueKind.Null ? RatingCheck(schema, block, rating) : null;
            default:
                return FormIssues.WrongType;
        }
    }

    private static string? RatingCheck(FormSchemaDocument schema, FormBlock block, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var step))
        {
            return FormIssues.WrongType;
        }

        var scale = schema.Scales.FirstOrDefault(s => s.Code == block.Scale);
        return scale is null || step < scale.Min || step > scale.Max ? FormIssues.OutOfRange : null;
    }

    private static decimal? RatingOf(JsonElement answers, FormBlock block)
    {
        if (answers.ValueKind != JsonValueKind.Object || !answers.TryGetProperty(block.Id, out var value) || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("rating", out var rating) || rating.ValueKind != JsonValueKind.Number || !rating.TryGetInt32(out var step))
        {
            return null;
        }

        return step;
    }

    private static bool IsEmpty(FormBlock block, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Array => value.GetArrayLength() == 0,
        JsonValueKind.Object when block.Kind == FormBlockKinds.Competency => !value.TryGetProperty("rating", out var r) || r.ValueKind == JsonValueKind.Null,
        _ => false,
    };

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;

    private static int? Int(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static decimal? Dec(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d
        : v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) ? s : null;

    private static List<string>? StrList(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? [.. v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : null;

    private static Dictionary<string, string> Labels(JsonElement e, string name)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in v.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString())))
            {
                result[p.Name.Trim().ToLowerInvariant()] = p.Value.GetString()!.Trim();
            }
        }

        return result;
    }
}

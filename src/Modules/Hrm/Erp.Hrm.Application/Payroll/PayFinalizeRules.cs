using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// One share of a result line's cost allocation: the department (the org unit the share names, else the employee's unit), the cost-centre reference when the share
/// names one, an optional project, and its fraction of 1.
/// </summary>
public sealed record PayAllocationShare(Guid? DepartmentId, string? CostCenterRef, string? Project, decimal Fraction);

/// <summary>A sum of result lines of one component with one cost allocation (what the database groups before the split).</summary>
public sealed record PayAllocatedSum(Guid ComponentId, string Allocation, decimal Amount);

/// <summary>A total of the finalized event (FR-HRM-PAY-30): one component in one department, cost centre and project of the company.</summary>
public sealed record PayAllocationTotal(Guid ComponentId, Guid? DepartmentId, string? CostCenterRef, string? Project, decimal Amount);

/// <summary>
/// The totals of a finalized run by component and cost allocation (slice S1.38b Build item 6, FR-HRM-PAY-30, FR-XM-27). A result line carries the allocation of the
/// employee's assignment on their last day in the run (<c>{assignmentId, orgUnitId, branchId, split: [{department | cost_center_ref, pct, project?}]}</c>, S1.35a);
/// each sum is split by the shares at four decimals, the last share taking what rounding left, so every component's total equals its lines exactly. A line without
/// a usable split goes whole to the employee's unit. Pure: no database, no clock.
/// </summary>
public static class PayAllocationRules
{
    /// <summary>The money scale of the data standard (numeric(19,4)).</summary>
    public const int Scale = 4;

    /// <summary>The shares of an allocation document; the employee's unit whole when it names no valid split (shares that do not sum to 1 are not guessed at).</summary>
    public static IReadOnlyList<PayAllocationShare> SharesOf(string allocation)
    {
        Guid? unit = null;
        var shares = new List<PayAllocationShare>();
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(allocation) ? "{}" : allocation);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("orgUnitId", out var u) && u.ValueKind == JsonValueKind.String && Guid.TryParse(u.GetString(), out var g))
                {
                    unit = g;
                }

                if (root.TryGetProperty("split", out var split) && split.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in split.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("pct", out var pct) || !TryDecimal(pct, out var fraction) || fraction <= 0m)
                        {
                            shares.Clear();
                            break;
                        }

                        Guid? department = item.TryGetProperty("department", out var d) && d.ValueKind == JsonValueKind.String && Guid.TryParse(d.GetString(), out var dg) ? dg : null;
                        var centre = item.TryGetProperty("cost_center_ref", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                        var project = item.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                        shares.Add(new PayAllocationShare(department ?? unit, centre, project, fraction));
                    }
                }
            }
        }
        catch (JsonException)
        {
            shares.Clear();
        }

        return shares.Count > 0 && shares.Sum(s => s.Fraction) == 1m ? shares : [new PayAllocationShare(unit, null, null, 1m)];
    }

    /// <summary>The amount split by the shares at four decimals; the last share takes the remainder, so the parts sum to the amount exactly.</summary>
    public static IReadOnlyList<decimal> Split(decimal amount, IReadOnlyList<PayAllocationShare> shares)
    {
        ArgumentNullException.ThrowIfNull(shares);
        var parts = new decimal[shares.Count];
        var given = 0m;
        for (var i = 0; i < shares.Count - 1; i++)
        {
            parts[i] = Math.Round(amount * shares[i].Fraction, Scale, MidpointRounding.ToEven);
            given += parts[i];
        }

        if (shares.Count > 0)
        {
            parts[^1] = amount - given;
        }

        return parts;
    }

    /// <summary>The totals of the sums by component, department, cost centre and project, in a stable order; zero totals are left out.</summary>
    public static IReadOnlyList<PayAllocationTotal> Totals(IEnumerable<PayAllocatedSum> sums)
    {
        ArgumentNullException.ThrowIfNull(sums);
        var totals = new Dictionary<(Guid, Guid?, string?, string?), decimal>();
        foreach (var sum in sums)
        {
            var shares = SharesOf(sum.Allocation);
            var parts = Split(sum.Amount, shares);
            for (var i = 0; i < shares.Count; i++)
            {
                var key = (sum.ComponentId, shares[i].DepartmentId, shares[i].CostCenterRef, shares[i].Project);
                totals[key] = totals.GetValueOrDefault(key) + parts[i];
            }
        }

        return [.. totals.Where(t => t.Value != 0m)
            .Select(t => new PayAllocationTotal(t.Key.Item1, t.Key.Item2, t.Key.Item3, t.Key.Item4, t.Value))
            .OrderBy(t => t.ComponentId).ThenBy(t => t.DepartmentId?.ToString() ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(t => t.CostCenterRef ?? string.Empty, StringComparer.Ordinal).ThenBy(t => t.Project ?? string.Empty, StringComparer.Ordinal)];
    }

    private static bool TryDecimal(JsonElement e, out decimal value)
    {
        value = 0m;
        return e.ValueKind switch
        {
            JsonValueKind.Number => e.TryGetDecimal(out value),
            JsonValueKind.String => decimal.TryParse(e.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }
}

/// <summary>
/// The stages after the lock (slice S1.38b Build items 7 and 8, rulings Q3 and Q5): what the stage log says about payment and posting, and whether a run may
/// close. A run moves forward only (locked, paid, posted, closed); paid and posted are facts of the log, so a run posted before payment records the payment too.
/// </summary>
public static class PayCloseRules
{
    public const string Paid = "paid";
    public const string Posted = "posted";

    /// <summary>The status after a run is marked paid: a locked run becomes paid; a posted run stays posted (the stage log records the payment).</summary>
    public static string AfterPaid(string status) => status == "locked" ? Paid : status;

    /// <summary>The status after a run is marked posted: locked and paid become posted.</summary>
    public static string AfterPosted(string status) => status is "locked" or Paid ? Posted : status;

    /// <summary>Whether a run with these facts may close: paid, and posted when the company requires the journal (<c>hrm.pay.journal_required</c>).</summary>
    public static bool Closable(bool paid, bool posted, bool journalRequired) => paid && (posted || !journalRequired);
}

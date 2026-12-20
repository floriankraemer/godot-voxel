using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoxelKit.Bench;

/// <summary>Outcome of one bench row. Info rows carry no budget and never affect the exit code.</summary>
internal enum BenchStatus { Pass, Fail, Skipped, Info }

/// <summary>Which side of the budget is allowed: <see cref="Max"/> means value must be at most the budget.</summary>
internal enum BudgetKind { None, Max, Min }

/// <summary>One line of the result table.</summary>
internal sealed record BenchRow(string Name, string Unit, double? Value, double? Budget, BudgetKind Kind, BenchStatus Status, string Note)
{
    /// <summary>A measured value checked against a budget.</summary>
    public static BenchRow Measure(string name, string unit, double value, double budget, BudgetKind kind, string note = "")
    {
        bool ok = kind == BudgetKind.Max ? value <= budget : value >= budget;
        return new BenchRow(name, unit, value, budget, kind, ok ? BenchStatus.Pass : BenchStatus.Fail, note);
    }

    /// <summary>A measured value with no budget.</summary>
    public static BenchRow Info(string name, string unit, double value, string note = "")
        => new(name, unit, value, null, BudgetKind.None, BenchStatus.Info, note);

    public static BenchRow Skipped(string name, string reason)
        => new(name, "", null, null, BudgetKind.None, BenchStatus.Skipped, reason);

    public static BenchRow Failed(string name, string reason)
        => new(name, "", null, null, BudgetKind.None, BenchStatus.Fail, reason);
}

internal static class Report
{
    private static string FormatNumber(double v)
    {
        if (Math.Abs(v) >= 1000) return v.ToString("#,0", CultureInfo.InvariantCulture);
        if (Math.Abs(v) >= 100) return v.ToString("0.#", CultureInfo.InvariantCulture);
        return v.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string ValueText(BenchRow r)
        => r.Value is double v ? (FormatNumber(v) + (r.Unit.Length > 0 ? " " + r.Unit : "")) : "-";

    private static string BudgetText(BenchRow r)
        => r.Budget is double b && r.Kind != BudgetKind.None
            ? (r.Kind == BudgetKind.Max ? "<= " : ">= ") + FormatNumber(b) + (r.Unit.Length > 0 ? " " + r.Unit : "")
            : "-";

    private static string StatusText(BenchStatus s) => s switch
    {
        BenchStatus.Pass => "PASS",
        BenchStatus.Fail => "FAIL",
        BenchStatus.Skipped => "SKIPPED",
        _ => "INFO",
    };

    public static void PrintTable(IReadOnlyList<BenchRow> rows, TextWriter w)
    {
        int nameW = "Row".Length, valW = "Value".Length, budW = "Budget".Length;
        foreach (var r in rows)
        {
            nameW = Math.Max(nameW, r.Name.Length);
            valW = Math.Max(valW, ValueText(r).Length);
            budW = Math.Max(budW, BudgetText(r).Length);
        }
        const int statW = 7;
        string Line(string a, string b, string c, string d, string e)
            => a.PadRight(nameW) + "  " + b.PadLeft(valW) + "  " + c.PadLeft(budW) + "  " + d.PadRight(statW) + (e.Length > 0 ? "  " + e : "");

        w.WriteLine(Line("Row", "Value", "Budget", "Status", "Note"));
        w.WriteLine(new string('-', nameW + valW + budW + statW + 6));
        foreach (var r in rows)
            w.WriteLine(Line(r.Name, ValueText(r), BudgetText(r), StatusText(r.Status), r.Note));
    }

    public static (int pass, int fail, int skipped, int info) Count(IReadOnlyList<BenchRow> rows)
    {
        int p = 0, f = 0, s = 0, i = 0;
        foreach (var r in rows)
        {
            switch (r.Status)
            {
                case BenchStatus.Pass: p++; break;
                case BenchStatus.Fail: f++; break;
                case BenchStatus.Skipped: s++; break;
                default: i++; break;
            }
        }
        return (p, f, s, i);
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
    };

    public static void WriteJson(string path, IReadOnlyList<BenchRow> rows, bool quick, bool allPassed)
    {
        var doc = new
        {
            generatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            quick,
            allPassed,
            machine = new
            {
                cores = Environment.ProcessorCount,
                os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            },
            rows,
        };
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(doc, JsonOpts), new UTF8Encoding(false));
    }
}

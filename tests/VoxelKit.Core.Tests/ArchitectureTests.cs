using System.Text.RegularExpressions;

namespace VoxelKit.Core.Tests;

/// <summary>
/// Keeps the core engine-independent: nothing under addons/voxelkit/Core may use Godot (or any other engine) types,
/// so the core stays usable from plain .NET (tests, bench, tools) and portable to other .NET engines.
/// The Godot build compiles Core together with the Godot side, so a stray <c>using Godot;</c> would compile there;
/// these tests catch it.
/// </summary>
public partial class ArchitectureTests
{
    // Code references only; comments and strings mentioning Godot (conventions, docs) are fine.
    [GeneratedRegex(@"^\s*(global\s+)?using\s+(static\s+)?(\w+\s*=\s*)?Godot\b|\bGodot\s*\.\s*[A-Z]", RegexOptions.Multiline)]
    private static partial Regex EngineReferenceRegex();
    private static readonly Regex EngineReference = EngineReferenceRegex();

    [Fact]
    public void CoreAssemblyReferencesNoEngineAssembly()
    {
        var refs = typeof(VoxelVolume).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToList();
        var engine = refs.Where(n => n.StartsWith("Godot", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(engine.Count == 0, "VoxelKit core references engine assemblies: " + string.Join(", ", engine));
    }

    [Fact]
    public void CoreSourcesUseNoGodotTypes()
    {
        string coreDir = FindCoreDir();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories))
        {
            string code = StripComments(File.ReadAllText(file));
            foreach (Match m in EngineReference.Matches(code))
            {
                int line = code.AsSpan(0, m.Index).Count('\n') + 1;
                offenders.Add($"{Path.GetRelativePath(coreDir, file)}:{line}: {m.Value.Trim()}");
            }
        }
        Assert.True(offenders.Count == 0,
            "addons/voxelkit/Core must not use Godot types (keep engine code in addons/voxelkit/*.cs):\n" + string.Join("\n", offenders));
    }

    /// <summary>Blanks // and /* */ comments and string literals but keeps newlines, so line numbers stay right.</summary>
    private static string StripComments(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
            }
            else if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                i += 2;
                while (i < s.Length && !(s[i] == '*' && i + 1 < s.Length && s[i + 1] == '/')) { if (s[i] == '\n') sb.Append('\n'); i++; }
                i += 2;
            }
            else if (s[i] == '"')
            {
                i++;
                while (i < s.Length && s[i] != '"') { if (s[i] == '\\') i++; else if (s[i] == '\n') sb.Append('\n'); i++; }
                i++;
                sb.Append("\"\"");
            }
            else sb.Append(s[i++]);
        }
        return sb.ToString();
    }

    private static string FindCoreDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "addons", "voxelkit", "Core");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("addons/voxelkit/Core not found above " + AppContext.BaseDirectory);
    }
}

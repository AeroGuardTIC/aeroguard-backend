using System.Xml.Linq;

namespace AeroGuard.Api.Tests;

// Reads .csproj ProjectReference XML rather than compiled assembly references:
// the compiler drops unused references, so reflection passes vacuously while projects are empty (ES-1 D4).
public class ArchitectureRulesTests
{
    // Allowed N-Tier edges from Blueprint Section 03 §03.2. Anything not listed is forbidden.
    private static readonly Dictionary<string, string[]> AllowedReferences = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AeroGuard.Models"] = [],
        ["AeroGuard.Business"] = ["AeroGuard.Models"],
        ["AeroGuard.DataAccess"] = ["AeroGuard.Business", "AeroGuard.Models"],
        ["AeroGuard.Api"] = ["AeroGuard.Business", "AeroGuard.DataAccess", "AeroGuard.Models"],
    };

    private static readonly string SrcRoot = Path.Combine(FindBackendRoot(), "src");

    public static IEnumerable<object[]> Projects => AllowedReferences.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Projects))]
    public void Project_references_only_allowed_tiers(string project)
    {
        var forbidden = ReadProjectReferences(project)
            .Except(AllowedReferences[project], StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.True(forbidden.Length == 0,
            $"{project} has forbidden ProjectReference(s): {string.Join(", ", forbidden)}");
    }

    [Fact]
    public void Every_source_project_has_an_architecture_rule()
    {
        var unruled = Directory.GetDirectories(SrcRoot)
            .Select(dir => Path.GetFileName(dir))
            .Where(name => !AllowedReferences.ContainsKey(name))
            .ToArray();

        Assert.True(unruled.Length == 0,
            $"Source project(s) without an architecture rule: {string.Join(", ", unruled)}");
    }

    [Fact]
    public void Parser_reads_real_references()
    {
        // Guards against a parser bug that would make the rules above pass on an empty set.
        Assert.Contains("AeroGuard.Business", ReadProjectReferences("AeroGuard.Api"));
    }

    [Fact]
    public void Controllers_reach_persistence_only_through_business_interfaces()
    {
        // Controllers stay thin: no DbContext, EF or DataAccess type, so every rule lives behind a Business contract.
        var controllers = Directory.GetFiles(Path.Combine(SrcRoot, "AeroGuard.Api", "Controllers"), "*.cs");
        Assert.NotEmpty(controllers); // a moved folder must fail, not pass on an empty set
        var offenders = controllers
            .Where(f => File.ReadLines(f).Any(l => l.Contains("AeroGuard.DataAccess") || l.Contains("Microsoft.EntityFrameworkCore")))
            .Select(Path.GetFileName).ToArray();
        Assert.True(offenders.Length == 0, $"Controllers must not use DataAccess or EF directly: {string.Join(", ", offenders)}");
    }

    [Theory]
    [InlineData("AeroGuard.Business")]
    [InlineData("AeroGuard.Models")]
    public void Business_and_Models_have_no_persistence_packages(string project)
    {
        // S03 §03.2: no EF Core, Identity store or SQL client outside DataAccess.
        var csproj = Path.Combine(SrcRoot, project, project + ".csproj");
        var packages = XDocument.Load(csproj).Descendants("PackageReference")
            .Select(p => (string?)p.Attribute("Include") ?? string.Empty);
        var forbidden = packages.Where(p =>
            p.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.OrdinalIgnoreCase)
            || p.Contains("SqlClient", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.True(forbidden.Length == 0, $"{project} references persistence packages: {string.Join(", ", forbidden)}");
    }

    private static string[] ReadProjectReferences(string project)
    {
        var csproj = Path.Combine(SrcRoot, project, project + ".csproj");
        Assert.True(File.Exists(csproj), $"Project file not found: {csproj}");

        return XDocument.Load(csproj)
            .Descendants("ProjectReference")
            .Select(r => ((string?)r.Attribute("Include") ?? string.Empty).Replace('\\', '/'))
            .Select(include => Path.GetFileNameWithoutExtension(include))
            .Where(name => name.Length > 0)
            .ToArray();
    }

    private static string FindBackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AeroGuard.Backend.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new InvalidOperationException("AeroGuard.Backend.sln not found above the test output directory.");
    }
}

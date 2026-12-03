using System.Xml.Linq;
using Xunit;

namespace AutocadMcp.Tests;

// The bundle itself is checked by CI-02, which assembles it.
public sealed class PackageContentsTests
{
    [Fact]
    public void AutoCAD_2026_loads_the_plugin_from_the_bundle_at_startup()
    {
        var package = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "PackageContents.xml")).Root!;

        Assert.Equal("ApplicationPackage", package.Name.LocalName);
        Assert.Equal("1.0", Value(package, "SchemaVersion"));
        Assert.True(Guid.TryParse(Value(package, "ProductCode"), out _));
        Assert.True(Guid.TryParse(Value(package, "UpgradeCode"), out _));
        Assert.NotEmpty(Value(package, "AppVersion"));
        Assert.NotEmpty(Value(package, "Name"));
        Assert.NotEmpty(Value(package, "Description"));
        Assert.NotEmpty(Value(Assert.Single(package.Elements("CompanyDetails")), "Name"));

        var components = Assert.Single(package.Elements("Components"));
        var requirements = Assert.Single(components.Elements("RuntimeRequirements"));
        Assert.Equal("Win64", Value(requirements, "OS"));
        Assert.Equal("AutoCAD*", Value(requirements, "Platform"));
        Assert.Equal("R25.1", Value(requirements, "SeriesMin"));
        Assert.Equal("R25.1", Value(requirements, "SeriesMax"));
        var entry = Assert.Single(components.Elements("ComponentEntry"));
        Assert.NotEmpty(Value(entry, "AppName"));
        Assert.Equal(".Net", Value(entry, "AppType"));
        Assert.Equal("./Contents/Windows/AutocadMcp.Plugin.dll", Value(entry, "ModuleName"));
        Assert.Equal("True", Value(entry, "LoadOnAutoCADStartup"));
    }

    private static string Value(XElement element, string attribute) =>
        element.Attribute(attribute)?.Value ?? "";
}

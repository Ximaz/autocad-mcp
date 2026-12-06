using AutocadMcp.Protocol;
using Xunit;

namespace AutocadMcp.Tests;

// SEC-03, the format rules. Paths are read as Windows paths on every system that runs the tests.
public class FilePathsTests
{
    private static readonly string[] Drawings = [FilePaths.Drawing];

    [Theory]
    [InlineData(@"C:\Plans\plan.dwg", @"C:\Plans\plan.dwg")]
    [InlineData(@"c:/Plans/Étage 1/plan.DWG", @"C:\Plans\Étage 1\plan.DWG")]
    [InlineData(@"C:\Plans\.\Old\..\\plan.dwg", @"C:\Plans\plan.dwg")]
    [InlineData(@"C:\plan.dwg", @"C:\plan.dwg")]
    [InlineData(@"\\server\share\Plans\plan.dwg", @"\\server\share\Plans\plan.dwg")]
    [InlineData(@"//server/share/plan.dwg", @"\\server\share\plan.dwg")]
    [InlineData(@"C:\Plans\console.dwg", @"C:\Plans\console.dwg")]
    [InlineData(@"C:\Plans\COM10.dwg", @"C:\Plans\COM10.dwg")]
    public void A_full_path_is_given_in_normal_form(string text, string expected)
    {
        Assert.True(FilePaths.TryNormalize(text, Drawings, out var path, out var problem), problem);
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData(@"D:\", @"D:\")]
    [InlineData(@"D:\Plans\", @"D:\Plans")]
    [InlineData(@"\\server\share\", @"\\server\share")]
    [InlineData(@"\\server\share\Plans\..", @"\\server\share")]
    public void A_folder_has_no_extension(string text, string expected)
    {
        Assert.True(FilePaths.TryNormalize(text, [], out var path, out var problem), problem);
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData(@"plan.dwg", "\"plan.dwg\" isn't a full path. Give one like C:\\Plans\\plan.dwg.")]
    [InlineData(@"Plans\plan.dwg", "\"Plans\\plan.dwg\" isn't a full path. Give one like C:\\Plans\\plan.dwg.")]
    [InlineData(@"C:plan.dwg", "\"C:plan.dwg\" isn't a full path. Give one like C:\\Plans\\plan.dwg.")]
    [InlineData(@"\Plans\plan.dwg", "\"\\Plans\\plan.dwg\" isn't a full path. Give one like C:\\Plans\\plan.dwg.")]
    [InlineData(@"1:\plan.dwg", "\"1:\\plan.dwg\" isn't a full path. Give one like C:\\Plans\\plan.dwg.")]
    [InlineData(@"\\?\C:\Plans\plan.dwg", "\"\\\\?\\C:\\Plans\\plan.dwg\" is a device path. Give a full path, like C:\\Plans\\plan.dwg.")]
    [InlineData(@"\\.\C:\Plans\plan.dwg", "\"\\\\.\\C:\\Plans\\plan.dwg\" is a device path. Give a full path, like C:\\Plans\\plan.dwg.")]
    [InlineData(@"//?/C:/plan.dwg", "\"//?/C:/plan.dwg\" is a device path. Give a full path, like C:\\Plans\\plan.dwg.")]
    [InlineData(@"\\server\plan.dwg", "\"\\\\server\\plan.dwg\" isn't a full network path, like \\\\server\\share\\plan.dwg.")]
    [InlineData(@"\\server\\share\plan.dwg", "\"\\\\server\\\\share\\plan.dwg\" isn't a full network path, like \\\\server\\share\\plan.dwg.")]
    [InlineData(@"C:\Plans\..\..\Windows\plan.dwg", "\"C:\\Plans\\..\\..\\Windows\\plan.dwg\" goes above C:\\ with \"..\".")]
    [InlineData(@"\\server\share\..\admin$\plan.dwg", "\"\\\\server\\share\\..\\admin$\\plan.dwg\" goes above \\\\server\\share\\ with \"..\".")]
    [InlineData(@"C:\Plans\NUL.dwg", "\"NUL.dwg\" is a name that Windows keeps for a device.")]
    [InlineData(@"C:\Plans\con .dwg", "\"con .dwg\" is a name that Windows keeps for a device.")]
    [InlineData(@"C:\Plans\lpt1.old.dwg", "\"lpt1.old.dwg\" is a name that Windows keeps for a device.")]
    [InlineData(@"C:\COM3\plan.dwg", "\"COM3\" is a name that Windows keeps for a device.")]
    [InlineData(@"C:\Plans\plan.dwg:secret", "\"plan.dwg:secret\" has a character that Windows refuses in names: < > : \" | ? * or a control character.")]
    [InlineData(@"C:\Plans\pl*n.dwg", "\"pl*n.dwg\" has a character that Windows refuses in names: < > : \" | ? * or a control character.")]
    [InlineData("C:\\Plans\\pl\u0000n.dwg", "\"pl\u0000n.dwg\" has a character that Windows refuses in names: < > : \" | ? * or a control character.")]
    [InlineData(@"C:\Plans.\plan.dwg", "\"Plans.\" ends with a dot or a space, which Windows drops.")]
    [InlineData(@"C:\Plans \plan.dwg", "\"Plans \" ends with a dot or a space, which Windows drops.")]
    [InlineData(@"C:\Plans\plan.dxf", "\"C:\\Plans\\plan.dxf\" must be a file ending with .dwg.")]
    [InlineData(@"C:\Plans\.dwg", "\"C:\\Plans\\.dwg\" must be a file ending with .dwg.")]
    [InlineData(@"C:\Plans\plan.dwg\..", "\"C:\\Plans\\plan.dwg\\..\" must be a file ending with .dwg.")]
    [InlineData(@"C:\", "\"C:\\\" must be a file ending with .dwg.")]
    public void Other_paths_are_refused_with_the_reason(string text, string expected)
    {
        Assert.False(FilePaths.TryNormalize(text, Drawings, out var path, out var problem));
        Assert.Null(path);
        Assert.Equal(expected, problem);
    }

    [Fact]
    public void A_template_can_be_a_drawing_too()
    {
        string[] templates = [FilePaths.Template, FilePaths.Drawing];

        Assert.True(FilePaths.TryNormalize(@"C:\Modèles\cartouche.dwt", templates, out _, out _));
        Assert.True(FilePaths.TryNormalize(@"C:\Modèles\cartouche.dwg", templates, out _, out _));
        Assert.False(FilePaths.TryNormalize(@"C:\Modèles\cartouche.dwt", Drawings, out _, out var problem));
        Assert.Equal("\"C:\\Modèles\\cartouche.dwt\" must be a file ending with .dwg.", problem);
        Assert.False(FilePaths.TryNormalize(@"C:\Modèles\cartouche.dws", templates, out _, out problem));
        Assert.Equal("\"C:\\Modèles\\cartouche.dws\" must be a file ending with .dwt or .dwg.", problem);
    }

    [Fact]
    public void The_normal_form_stays_the_same()
    {
        Assert.True(FilePaths.TryNormalize(@"c:/Plans/./A/../plan.dwg", Drawings, out var path, out _));
        Assert.True(FilePaths.TryNormalize(path, Drawings, out var again, out _));
        Assert.Equal(path, again);
    }
}

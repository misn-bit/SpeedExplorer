using SpeedExplorer;

namespace SpeedExplorer.Tests;

public sealed class DriveIconKeyTests
{
    [Theory]
    [InlineData("C:\\", true, "C:\\|c")]
    [InlineData("C:\\", false, "C:\\|g")]
    [InlineData("D:\\", true, "D:\\|c")]
    [InlineData("E:\\Game Drive", false, "E:\\Game Drive|g")]
    public void BuildDriveIconKeyUsesFullPathAndColorMode(string path, bool colored, string expected)
    {
        var item = new FileItem { FullPath = path };

        string actual = MainForm.ListViewInteractionController.BuildDriveIconKey(item, colored);

        Assert.Equal(expected, actual);
    }
}

using Jellyboost.Archive;
using Xunit;

namespace Jellyboost.Integration.Tests;

public class ArchiveDiskInfoTests
{
    [Fact]
    public void FoldersOnOneDiskShareAVolume()
    {
        var root = Directory.CreateTempSubdirectory("jb-disk-");
        try
        {
            var movies = Directory.CreateDirectory(Path.Combine(root.FullName, "movies")).FullName;
            var series = Directory.CreateDirectory(Path.Combine(root.FullName, "series")).FullName;
            IArchiveDiskInfo disk = new SystemArchiveDiskInfo();
            Assert.Equal(disk.GetVolumeId(movies), disk.GetVolumeId(series));
            Assert.Equal(disk.GetVolumeId(movies), disk.GetVolumeId(Path.Combine(series, "not yet created")));
        }
        finally
        {
            root.Delete(true);
        }
    }
}

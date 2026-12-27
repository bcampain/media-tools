using FluentAssertions;
using MediaTools.Domain.FileMapping;

namespace MediaTools.Domain.Tests;

public class TempFileNameTests
{
    [Fact]
    public void For_AddsPrefix_InTheSameFolder()
    {
        TempFileName.For("/staging/movies/Alien.norm.mp4")
            .Should().Be("/staging/movies/_tmp_Alien.norm.mp4");
    }

    [Fact]
    public void IsTemp_RecognizesWhatForMakes()
    {
        TempFileName.IsTemp(TempFileName.For("/staging/tv/Show/S01E01.mp4")).Should().BeTrue();
    }

    [Theory]
    [InlineData("/staging/clips/_someone - clip.norm.mp4")]   // a real name can start with "_"
    [InlineData("/staging/_tmp_/Alien.norm.mp4")]             // only the file name counts
    [InlineData("/staging/movies/Alien.norm.mp4")]
    public void IsTemp_LeavesRealFilesAlone(string path)
    {
        TempFileName.IsTemp(path).Should().BeFalse();
    }
}

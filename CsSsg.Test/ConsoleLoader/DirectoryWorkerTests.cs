extern alias Loader;

using Loader::CsSsg.ConsoleLoader.Worker;

namespace CsSsg.Test.ConsoleLoader;

public class DirectoryWorkerTests
{
    [Fact]
    public void TestCreateNameFilter_NullOrEmptyMatchesEverything()
    {
        Assert.True(DirectoryWorker.CreateNameFilter(null)("anything.md"));
        Assert.True(DirectoryWorker.CreateNameFilter([])("anything.md"));
    }

    [Fact]
    public void TestCreateNameFilter_SingleConstraint()
    {
        var start = DirectoryWorker.CreateNameFilter(["start:post-"]);
        Assert.True(start("post-one.md"));
        Assert.False(start("other.md"));

        var end = DirectoryWorker.CreateNameFilter(["end:.md"]);
        Assert.True(end("post-one.md"));
        Assert.False(end("post-one.png"));
    }

    [Fact]
    public void TestCreateNameFilter_ArrayUsesIntersection()
    {
        var filter = DirectoryWorker.CreateNameFilter(["start:post-", "end:.md"]);
        Assert.True(filter("post-one.md"));
        Assert.False(filter("post-one.png"));
        Assert.False(filter("other.md"));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("middle:foo")]
    [InlineData("")]
    public void TestCreateNameFilter_RejectsInvalidConstraint(string filter)
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            DirectoryWorker.CreateNameFilter([filter]));
        Assert.Contains("invalid filter", exception.Message);
    }
}

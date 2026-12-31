using CsSsg.Src.Media;
using MObject = CsSsg.Src.SharedTypes.ContentBlob;

namespace CsSsg.Test.Media;

public class ModelsTest
{
#region MObject
    [Theory]
    [InlineData("aa#bb.cc", "aa-bb.cc")]
    [InlineData("aa.bb.cc", "aa-bb.cc")]
    public void VerifyMObject_SlugGeneration_MindsTheExtension(string input, string expected)
    {
        Assert.Equal(expected, Entry.SlugifyFilename(input));
    }

    [Fact]
    public void VerifyMObject_StoresMetadata()
    {
        var lastModified = DateTimeOffset.UtcNow;
        var obj = new MObject("a/a", "dbmediastorage:abc", 42, lastModified);

        Assert.Equal("a/a", obj.ContentType);
        Assert.Equal("dbmediastorage:abc", obj.ContentLocation);
        Assert.Equal(42, obj.Size);
        Assert.Equal(lastModified, obj.LastModified);
    }
#endregion
}
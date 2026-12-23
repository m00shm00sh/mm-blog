using CsSsg.Src.Search;

namespace CsSsg.Test.Search;

public class BgeOnnxEmbeddingGeneratorTests
{
    [Fact]
    public void TestFormatPrompt_AppliesInstructionOnlyToQueries()
    {
        Assert.Equal(
            BgeOnnxEmbeddingGenerator.QueryInstruction + "cats",
            BgeOnnxEmbeddingGenerator.FormatPrompt("cats", EmbeddingInputKind.Query));
        Assert.Equal(
            "cats",
            BgeOnnxEmbeddingGenerator.FormatPrompt("cats", EmbeddingInputKind.Document));
    }
}

using System.Text;
using LlmRag.Core.Rag;

namespace LlmRag.Tests.Core;

public class TextChunkerTests
{
    [Fact]
    public void Split_ShortText_ReturnsOneChunk()
    {
        Assert.Equal(["短短一句話"], TextChunker.Split("短短一句話"));
    }

    [Fact]
    public void Split_Whitespace_ReturnsEmpty()
    {
        Assert.Empty(TextChunker.Split("   \n\t "));
    }

    [Fact]
    public void Split_LongText_ChunksOverlap()
    {
        var text = string.Concat(Enumerable.Range(0, 1200).Select(i => (char)('一' + i)));

        var chunks = TextChunker.Split(text, chunkSize: 500, overlap: 100);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(chunks[0][^100..], chunks[1][..100]);
        Assert.Equal(chunks[1][^100..], chunks[2][..100]);
        Assert.EndsWith(text[^50..], chunks[^1]);
    }

    [Fact]
    public void Split_DoesNotBreakSurrogatePairs()
    {
        // "a" 讓每個 emoji（2 個 UTF-16 字元）的邊界落在奇數位置，容易被切在中間
        var text = "a" + string.Concat(Enumerable.Repeat("😀", 400));

        var chunks = TextChunker.Split(text);

        Assert.True(chunks.Count > 1);
        foreach (var chunk in chunks)
            Assert.DoesNotContain(chunk.EnumerateRunes(), r => r == Rune.ReplacementChar);
    }

    [Theory]
    [InlineData(500, 500)]
    [InlineData(500, 600)]
    [InlineData(500, -1)]
    public void Split_BadOverlap_Throws(int chunkSize, int overlap)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TextChunker.Split("x", chunkSize, overlap));
    }
}

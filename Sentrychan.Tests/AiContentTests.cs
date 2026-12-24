using Sentrychan.Core.Vault;

namespace Sentrychan.Tests;

public class AiContentTests
{
    [Theory]
    [InlineData("[AI] Something", true)]
    [InlineData("[Circle] A title [AI Generated]", true)]
    [InlineData("[ai-generated] A title", true)]
    [InlineData("A title (AI)", true)]
    [InlineData("A title [English, AI]", true)]
    [InlineData("A title [AI, uncensored]", true)]
    [InlineData("【AI生成】A title", true)]
    [InlineData("An AI-generated title", true)]
    [InlineData("[Circle (Ai)] A title", false)]            // an artist's name
    [InlineData("AI no Idenshi - 01 [1080p]", false)]       // a show's title
    [InlineData("[MAID] A title [AIR]", false)]
    [InlineData("Ai to Kiseki", false)]
    [InlineData("", false)]
    public void Goes_by_the_tag(string title, bool tagged) => Assert.Equal(tagged, AiContent.IsTagged(title));

    [Fact]
    public void Only_hides_in_secret_mode_and_when_asked()
    {
        var before = Privacy.SecretModeActive;
        try
        {
            AiContent.Hide = true;
            Privacy.SecretModeActive = () => false;
            Assert.False(AiContent.Hides("[AI] x"));
            Privacy.SecretModeActive = () => true;
            Assert.True(AiContent.Hides("[AI] x"));
            AiContent.Hide = false;
            Assert.False(AiContent.Hides("[AI] x"));
        }
        finally { AiContent.Hide = false; Privacy.SecretModeActive = before; }
    }
}

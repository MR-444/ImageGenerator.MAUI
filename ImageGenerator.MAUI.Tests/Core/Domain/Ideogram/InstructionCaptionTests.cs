using System.Text.Json.Nodes;
using FluentAssertions;
using ImageGenerator.MAUI.Core.Domain.Ideogram;

namespace ImageGenerator.MAUI.Tests.Core.Domain.Ideogram;

/// <summary>
/// The instruction-caption rules mirror Ideogram's CaptionVerifier. The two captions below passed
/// that verifier and produced the intended edits on the user's server.
/// </summary>
public class InstructionCaptionTests
{
    private const string AwningEdit =
        """{"instruction_caption":{"high_level_instruction":"The same café from image 1 with the awning lettering changed to \"NEW SIGN\"","content_change_instructions":[{"type":"text_reference:text_modify","desc":"Replace the cream lettering \"EMBERFORGE\" on the awning from image 1 with \"NEW SIGN\" in the same cream serif capitals, centered on the awning."}],"content_that_stay_the_same":[{"type":"object_reference:object_same","desc":"The scalloped awning from image 1 in exactly its deep burgundy red colour."},{"type":"background_reference","desc":"Everything else exactly as in image 1."}],"style_change_instructions":[],"style_that_stay_the_same":[{"type":"style_reference","desc":"The warm late-afternoon photographic look and colours of image 1."}]}}""";

    private const string BicycleRemoval =
        """{"instruction_caption":{"high_level_instruction":"The same café from image 1 without the red bicycle","content_change_instructions":[{"type":"object_remove","desc":"Remove the red bicycle on the right of image 1 completely, together with its wicker basket and the baguette in it."}],"content_that_stay_the_same":[{"type":"background_reference","desc":"Everything else exactly as in image 1."}],"style_change_instructions":[],"style_that_stay_the_same":[]}}""";

    [Theory]
    [InlineData(AwningEdit)]
    [InlineData(BicycleRemoval)]
    public void Verify_AcceptsCaptionsThatPassedIdeogramsVerifier(string caption)
    {
        InstructionCaption.Verify(caption).Should().BeEmpty();
    }

    [Theory]
    [InlineData(AwningEdit)]
    [InlineData(BicycleRemoval)]
    public void FromModelReply_KeepsAValidCaptionAsItIs(string caption)
    {
        var result = InstructionCaption.FromModelReply(caption);

        result.Error.Should().BeNull();
        result.Json.Should().Be(caption, "an already ordered caption is re-emitted unchanged, umlauts and quotes included");
    }

    [Fact]
    public void FromModelReply_DropsTargetCanvas_AndPutsKeysInOrder()
    {
        const string reply =
            """
            {"target_canvas":{"aspect_ratio":"3:2"},
             "instruction_caption":{
               "content_change_instructions":[{"desc":"Remove the bicycle in image 1.","type":"object_remove","bbox":[1,2,3,4]}],
               "high_level_instruction":"Image 1 without the bicycle",
               "style_that_stay_the_same":[],
               "content_that_stay_the_same":[],
               "style_change_instructions":[],
               "notes":"not in the schema"}}
            """;

        var result = InstructionCaption.FromModelReply(reply);

        result.Error.Should().BeNull();
        var root = JsonNode.Parse(result.Json!)!.AsObject();
        root.Select(p => p.Key).Should().Equal(InstructionCaption.RootKey);
        var caption = root[InstructionCaption.RootKey]!.AsObject();
        caption.Select(p => p.Key).Should().Equal(InstructionCaption.KeyOrder);
        caption["content_change_instructions"]![0]!.AsObject().Select(p => p.Key)
            .Should().Equal("type", "desc");
    }

    [Theory]
    [InlineData("Here is the JSON:\n" + BicycleRemoval + "\nHope this helps.")]
    [InlineData("```json\n" + BicycleRemoval + "\n```")]
    public void FromModelReply_FindsTheObjectInsideProseOrAFence(string reply)
    {
        InstructionCaption.FromModelReply(reply).Json.Should().Be(BicycleRemoval);
    }

    [Fact]
    public void FromModelReply_RefusesAReplyMissingAField()
    {
        const string reply = """{"instruction_caption":{"high_level_instruction":"x","content_change_instructions":[]}}""";

        var result = InstructionCaption.FromModelReply(reply);

        result.Json.Should().BeNull();
        result.Error.Should().Contain("content_that_stay_the_same").And.Contain("must exist");
    }

    [Fact]
    public void FromModelReply_RefusesAnEntryWhoseDescIsNotAString()
    {
        const string reply =
            """{"instruction_caption":{"high_level_instruction":"x","content_change_instructions":[{"type":"object_remove","desc":["a","b"]}],"content_that_stay_the_same":[],"style_change_instructions":[],"style_that_stay_the_same":[]}}""";

        InstructionCaption.FromModelReply(reply).Error.Should().Contain("content_change_instructions[0].desc: expected a string");
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("""{"high_level_description":"a text-to-image caption"}""")]
    public void FromModelReply_RefusesWhatIsNoInstructionCaption(string reply)
    {
        InstructionCaption.FromModelReply(reply).Json.Should().BeNull();
    }

    [Fact]
    public void Verify_FlagsWrongKeyOrderAndUnknownKeys_LikeTheVerifier()
    {
        const string caption =
            """{"instruction_caption":{"content_change_instructions":[],"high_level_instruction":"x","content_that_stay_the_same":[{"desc":"d","type":"t"}],"style_change_instructions":[],"style_that_stay_the_same":[]},"extra":1}""";

        var problems = InstructionCaption.Verify(caption);

        problems.Should().Contain(p => p.StartsWith("root: unknown keys [extra]"));
        problems.Should().Contain(p => p.StartsWith("instruction_caption: key order"));
        problems.Should().Contain(p => p.StartsWith("instruction_caption.content_that_stay_the_same[0]: key order"));
    }

    [Theory]
    [InlineData(BicycleRemoval, true)]
    [InlineData("""{"instruction_caption":{}}""", true)]
    [InlineData("remove the bicycle", false)]
    [InlineData("""{"high_level_description":"x"}""", false)]
    [InlineData("{ broken", false)]
    public void LooksLikeInstructionCaption(string text, bool expected)
    {
        InstructionCaption.LooksLikeInstructionCaption(text).Should().Be(expected);
    }
}

using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>A node as block text (<see cref="YamlBlocks"/>).</summary>
public class YamlBlocksTests
{
    [Fact]
    public void Maps_and_lists_are_nested_two_spaces_in_and_a_reserved_word_is_quoted()
    {
        var node = YamlWriter.Read("{\"id\": \"a\", \"with\": {\"tags\": [\"unit\", \"no\"]}}", "test");

        Assert.Equal("id: a\nwith:\n  tags:\n    - unit\n    - \"no\"", YamlBlocks.BlockYaml(node));
    }
}

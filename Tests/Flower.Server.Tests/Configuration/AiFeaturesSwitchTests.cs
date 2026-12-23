using System.Text.Json.Nodes;

using Flower.Server.Configuration;

namespace Flower.Server.Tests.Configuration;

// AiFeaturesEnabled was one switch over Vibe Playlists and Endless Play. What
// it said is carried over to theirs, once.
public class AiFeaturesSwitchTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("flower-ai-switch-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("""{"AiFeaturesEnabled": false, "VibeEnabled": true, "EndlessPlayEnabled": true}""", false, false)]
    [InlineData("""{"AiFeaturesEnabled": true}""", true, null)]
    [InlineData("""{"AiFeaturesEnabled": true, "VibeEnabled": false, "EndlessPlayEnabled": true}""", false, true)]
    [InlineData("""{"Alias": "lambda"}""", null, null)]
    public void What_it_said_carries_over_to_each_feature(string section, bool? vibe, bool? endlessPlay)
    {
        var path = Path.Combine(_directory, ServerDataDirectory.SettingsFileName);
        File.WriteAllText(path, $$"""{ "Flower": {{section}} }""");

        ServerDataDirectory.CarryOverAiFeaturesSwitch(_directory);

        var saved = JsonNode.Parse(File.ReadAllText(path))!["Flower"]!;
        Assert.Null(saved[ServerDataDirectory.RetiredAiFeaturesSwitch]);
        Assert.Equal(vibe, (bool?)saved["VibeEnabled"]);
        Assert.Equal(endlessPlay, (bool?)saved["EndlessPlayEnabled"]);
    }
}

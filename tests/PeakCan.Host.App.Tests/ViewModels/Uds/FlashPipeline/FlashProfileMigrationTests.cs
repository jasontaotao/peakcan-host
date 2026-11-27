using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds.FlashPipeline;

public sealed class FlashProfileMigrationTests
{
    private const string LegacyJson = """
    {
      "Name": "legacy",
      "ProgrammingCanId": { "RequestId": 1808, "ResponseId": 1888, "FunctionalId": 2015 },
      "Steps": [
        {
          "Kind": 10,
          "IsEnabled": true,
          "DtcControl": { "SubFunction": 1, "DtcGroup": 16711680 }
        }
      ]
    }
    """;

    [Fact]
    public void Legacy_Numeric_Kind_And_NonDefault_Group_Are_Loaded()
    {
        var profile = FlashProfile.FromJson(LegacyJson, out var warnings);

        profile.Steps.Should().ContainSingle();
        profile.Steps[0].Kind.Should().Be(FlashStepKind.DtcControl);
        profile.Steps[0].DtcControl!.DtcGroup.Should().Be(0x00FF0000u); // 16711680: legacy group preserved verbatim
        warnings.Should().ContainSingle(w => w.Contains("读取型") || w.Contains("SubFunction"));
    }

    [Fact]
    public void Re_Serializing_After_Migration_Does_Not_Emit_SubFunction()
    {
        var profile = FlashProfile.FromJson(LegacyJson, out _);

        var json = profile.ToJson();

        json.Should().NotContain("SubFunction");
    }
}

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

    [Fact]
    public void Legacy_SecurityAccess_Flat_Fields_Are_Migrated_Into_The_Group()
    {
        // Phase 1.1 profiles have no grouped SecurityAccess object. Grouped-first consumers
        // (preflight/factory/executor) must still see the operator's flat Dll config.
        const string json = """
        {
          "Steps": [
            {
              "Kind": 2,
              "IsEnabled": true,
              "SecurityLevel": 3,
              "SecurityMode": 1,
              "ManualKeyHex": "",
              "DllPath": "C:\\oem\\seedkey.dll",
              "SeedLength": 16
            }
          ]
        }
        """;

        var profile = FlashProfile.FromJson(json, out _);
        var step = profile.Steps.Single();

        step.SecurityAccess!.Level.Should().Be(3);
        step.SecurityAccess.Mode.Should().Be(SecurityAccessMode.Dll);
        step.SecurityAccess.DllPath.Should().Be(@"C:\oem\seedkey.dll");
        step.SecurityAccess.SeedLength.Should().Be(16);
    }

    [Fact]
    public void Current_Format_SecurityAccess_Group_Is_Not_Overwritten_By_Stale_Flat_Fields()
    {
        // A profile saved after Phase 2 can carry a stale flat Mode (synced only at
        // construction) next to the edited group. The group must win.
        const string json = """
        {
          "Steps": [
            {
              "Kind": 2,
              "IsEnabled": true,
              "SecurityAccess": {
                "Level": 1,
                "Mode": 1,
                "ManualKeyHex": "",
                "DllPath": "C:\\oem\\seedkey.dll",
                "SeedLength": null
              },
              "SecurityLevel": 1,
              "SecurityMode": 0,
              "ManualKeyHex": "",
              "DllPath": "",
              "SeedLength": null
            }
          ]
        }
        """;

        var profile = FlashProfile.FromJson(json, out _);
        var step = profile.Steps.Single();

        step.SecurityAccess!.Mode.Should().Be(SecurityAccessMode.Dll,
            "分组字段存在时以分组为准，扁平字段只是旧格式遗留");
        step.SecurityAccess.DllPath.Should().Be(@"C:\oem\seedkey.dll");
    }
}

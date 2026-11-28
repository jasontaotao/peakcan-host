using FluentAssertions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class SecurityKeyResolverTests
{
    private static FlashProfile ProfileWith(params (byte Level, SecurityAccessMode Mode, string Key)[] steps)
    {
        var p = new FlashProfile();
        p.Steps!.Clear();
        foreach (var (level, mode, key) in steps)
        {
            var step = new FlashStep(FlashStepKind.SecurityAccess);
            step.SecurityAccess!.Level = level;
            step.SecurityAccess.Mode = mode;
            step.SecurityAccess.ManualKeyHex = key;
            p.Steps.Add(step);
        }
        return p;
    }

    [Fact]
    public void No_Matching_Step_Is_An_Error()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x03, SecurityAccessMode.Manual, "AABB")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Be("未找到匹配的 SecurityAccess 配置");
    }

    [Fact]
    public void Other_Levels_Do_Not_Create_A_Conflict()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x03, SecurityAccessMode.Manual, "CCDD"));
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeTrue();
        r.Key.Should().Equal(new byte[] { 0xAA, 0xBB });
    }

    [Fact]
    public void Foreign_Level_Invalid_Key_Is_Ignored_Not_Decoded()
    {
        // 固定判定顺序：先 Kind+IsEnabled，再 level。若先解码后过滤，
        // 外等级上的 "ZZ" 会被当成非法 key 报错，本次合法解锁反而被拦下。
        var profile = ProfileWith(
            (0x01, SecurityAccessMode.Manual, "AABB"),
            (0x03, SecurityAccessMode.Manual, "ZZ"));
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeTrue();
        r.Key.Should().Equal(new byte[] { 0xAA, 0xBB });
        r.Error.Should().BeNull();
    }

    [Fact]
    public void Same_Level_Same_Key_Is_Equivalent()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x01, SecurityAccessMode.Manual, "aa bb"));
        new SecurityAccessKeyResolver().Resolve(profile, 0x01).Ok.Should().BeTrue();
    }

    [Fact]
    public void Same_Level_Different_Key_Is_A_Conflict_Naming_Steps_But_Not_Keys()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x01, SecurityAccessMode.Manual, "CCDD"));
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Contain("冲突")
            .And.Contain("1「").And.Contain("2「")   // 两个步骤号都要点名
            .And.Contain("安全访问")                  // 步骤种类名
            .And.NotContain("AABB").And.NotContain("CCDD");
    }

    [Fact]
    public void Mixed_Modes_Are_A_Source_Conflict()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"), (0x01, SecurityAccessMode.Dll, ""));
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Contain("来源冲突");
    }

    [Fact]
    public void Dll_Only_Is_Blocked_Not_Silently_Falling_Back()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x01, SecurityAccessMode.Dll, "")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Contain("暂不支持");
    }

    [Fact]
    public void Empty_Key_Is_Rejected_With_The_Fixed_Message()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x01, SecurityAccessMode.Manual, "")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Be(ManualKeyHex.EmptyMessage);
    }

    [Fact]
    public void Invalid_Key_Is_Rejected_With_The_Fixed_Message()
    {
        var r = new SecurityAccessKeyResolver().Resolve(ProfileWith((0x01, SecurityAccessMode.Manual, "ZZ")), 0x01);
        r.Ok.Should().BeFalse();
        r.Error.Should().Be(ManualKeyHex.InvalidMessage);
    }

    [Fact]
    public void Disabled_Steps_Are_Ignored()
    {
        var profile = ProfileWith((0x01, SecurityAccessMode.Manual, "AABB"));
        profile.Steps![0].IsEnabled = false;
        var r = new SecurityAccessKeyResolver().Resolve(profile, 0x01);
        r.Ok.Should().BeFalse();
    }

    [Fact]
    public void Null_Profile_Is_An_Error()
    {
        new SecurityAccessKeyResolver().Resolve(null, 0x01).Ok.Should().BeFalse();
    }
}

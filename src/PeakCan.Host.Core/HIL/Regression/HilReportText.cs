namespace PeakCan.Host.Core.HIL.Regression;

internal static class HilReportText
{
    internal const int MaxText = 2048;
    internal const string Hidden = "已隐藏";

    // 消息可能来自测试脚本或异常。遇到路径、凭据标记时整段隐藏，避免遗漏多行值。
    private static readonly string[] Sensitive = [@"\", ":/", "//", "password", "secret", "token", "key=",
        "key:", "key =", "key :", "api_key", "api-key", "entropy", "authorization", "密码", "密钥", "口令", "凭据"];
    internal static string? Safe(string? text) => text is null ? null :
        text.Length > MaxText || text.StartsWith('/') || text.Contains(" /", StringComparison.Ordinal) || Sensitive.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase))
            ? Hidden : text;
}

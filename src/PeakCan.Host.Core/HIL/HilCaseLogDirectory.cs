namespace PeakCan.Host.Core.HIL;

/// <summary>用例报文目录的唯一解析入口；空白输入回落到本机默认目录。</summary>
public static class HilCaseLogDirectory
{
    public static string Resolve(string? configuredDirectory, string? localAppData = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
            return System.IO.Path.GetFullPath(configuredDirectory.Trim());

        var root = string.IsNullOrWhiteSpace(localAppData)
            ? System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData)
            : localAppData;
        return System.IO.Path.GetFullPath(System.IO.Path.Combine(root, "PeakCanHost", "hil-reports", "case-logs"));
    }
}

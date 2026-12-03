// 测试的临时／验证文件根目录。
internal static class MdaWorkRoot
{
    public static string Root { get; } = Resolve();

    public static string Path(string relative) => System.IO.Path.Combine(Root, relative);

    private static string Resolve()
    {
        string? configured = Environment.GetEnvironmentVariable("MDA_WORK_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
            return System.IO.Path.GetFullPath(configured);
        return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MDA-Work");
    }
}

using System;

namespace FileFlow;

/// <summary>
/// 自定义入口点：App 不再使用 StartupUri，由 OnStartup 按参数分流
/// （launcher 转发 / 命令行模式 / 正常启动）。
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

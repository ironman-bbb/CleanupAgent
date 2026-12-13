using System.IO;
using System.Windows;
using Cleanup.Core;
namespace Cleanup.Desktop;
public partial class App:Application
{
    private FileStream? instance;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);var index=Array.IndexOf(e.Args,"--data-dir");var root=index>=0&&index+1<e.Args.Length?Path.GetFullPath(e.Args[index+1]):Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CleanupAgent");Directory.CreateDirectory(root);
        try{instance=new FileStream(Path.Combine(root,"desktop.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}catch(IOException){MessageBox.Show("此数据目录已有程序运行，请切回原窗口。","清理助手");Shutdown();return;}
        new MainWindow(new Store(root)).Show();
    }
    protected override void OnExit(ExitEventArgs e){instance?.Dispose();base.OnExit(e);}
}

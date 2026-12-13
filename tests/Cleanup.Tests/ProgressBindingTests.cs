using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Data;
using Cleanup.Core;
using Cleanup.Desktop;
using Xunit;
namespace Cleanup.Tests;
public sealed class ProgressBindingTests
{
    [Fact]public void RealTaskTemplateReadsReadonlyProgressAndRefreshesOnResume()
    {
        Exception? failure=null;
        var thread=new Thread(()=>
        {
            try
            {
                using var fixture=new Fixture();
                fixture.Store.Save("database",Fixture.Db.Id,Fixture.Db);
                var saved=fixture.Store.CreateSaved(Fixture.Plan(),"持久化任务");fixture.Store.AddCandidates(saved.Run.Id,0,[ValueCell.From(1),ValueCell.From(2)]);fixture.Store.Seal(saved.Run.Id,default);fixture.Store.Checkpoint(saved.Run.Id,1,1,0,0);fixture.Store.State(saved.Run.Id,"已暂停");
                var window=new MainWindow(fixture.Store){ShowActivated=false,ShowInTaskbar=false,WindowStartupLocation=System.Windows.WindowStartupLocation.Manual,Left=-20000,Top=-20000};
                try
                {
                    window.Show();
                    ((TabControl)typeof(MainWindow).GetField("tabs",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!).SelectedIndex=1;window.UpdateLayout();window.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    var jobs=(DataGrid)typeof(MainWindow).GetField("jobs",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!;
                    var column=Assert.Single(jobs.Columns.OfType<DataGridTemplateColumn>(),c=>Equals(c.Header,"检查进度"));
                    var checkColumn=Assert.Single(jobs.Columns.OfType<DataGridTemplateColumn>(),c=>c.Header is CheckBox);
                    IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject root){for(var i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);i++){var child=System.Windows.Media.VisualTreeHelper.GetChild(root,i);yield return child;foreach(var nested in Descendants(child))yield return nested;}}
                    var check=Assert.Single(Descendants(jobs).OfType<CheckBox>(),c=>Equals(c.Tag,"TaskSelection"));check.IsChecked=true;check.RaiseEvent(new System.Windows.RoutedEventArgs(CheckBox.ClickEvent));
                    typeof(MainWindow).GetMethod("RefreshTasks",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(window,[null]);
                    var marks=(HashSet<string>)typeof(MainWindow).GetField("checkedTasks",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!;Assert.Contains(saved.Definition.Id,marks);
                    var actionColumn=Assert.Single(jobs.Columns.OfType<DataGridTemplateColumn>(),c=>Equals(c.Header,"任务操作"));actionColumn.CellTemplate.Seal();var actions=(StackPanel)actionColumn.CellTemplate.LoadContent();Assert.Equal(new[]{"启动/继续","停止","删除","更多 ▾"},actions.Children.OfType<Button>().Select(b=>(string)b.Content));
                    column.CellTemplate.Seal(); var panel=(ProgressBar)column.CellTemplate.LoadContent();
                    Assert.Equal(BindingMode.OneWay,BindingOperations.GetBinding(panel,ProgressBar.ValueProperty)!.Mode);
                    var plan=Fixture.Plan();
                    var task=new TaskRecord("sample",plan,plan.Hash,"已暂停",1000,250,245,0,5,null,null,null,DateTimeOffset.UtcNow);
                    panel.DataContext=task;
                    panel.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.Equal(25d,panel.Value);
                    Assert.False(panel.IsIndeterminate);
                    panel.DataContext=task with{Cursor=750,State="执行中"};
                    panel.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.Equal(75d,panel.Value);
                    panel.DataContext=task with{Cursor=1000,State="已完成"};
                    panel.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.Equal(100d,panel.Value);
                    panel.DataContext=task with{State="准备中"};
                    panel.Dispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.True(panel.IsIndeterminate);
                    foreach(var text in jobs.Columns.OfType<DataGridTextColumn>())Assert.Equal(BindingMode.OneWay,((Binding)text.Binding).Mode);
                }
                finally{window.Close();}
            }
            catch(Exception ex){failure=ex;}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(20)),"WPF测试超时");
        if(failure is not null)ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cleanup.Core;
namespace Cleanup.Desktop;
public sealed partial class MainWindow
{
    private readonly RunQueue runQueue=new();
    private readonly HashSet<string> checkedTasks=[];
    private bool pumping;
    private void BuildBatchToolbar(Panel bar)
    {
        Button(bar,"启动勾选任务",()=>StartRows(CheckedRows()));
        Button(bar,"停止勾选任务",()=>StopRows(CheckedRows()));
        Button(bar,"删除勾选任务",()=>DeleteRows(CheckedRows()));
        Button(bar,"刷新",()=>{RefreshTasks();return Task.CompletedTask;});
        bar.Children.Add(new TextBlock{Text="勾选后可批量操作；多个任务排队执行",VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(12,0,0,0)});
    }
    private List<TaskRecord> CheckedRows()
    {
        var rows=store.LatestRuns().Where(t=>checkedTasks.Contains(store.DefinitionForRun(t.Id).Id)).ToList();
        if(rows.Count==0)throw new InvalidOperationException("请先勾选要操作的任务。");return rows;
    }
    private void BuildCheckColumn()
    {
        var all=new CheckBox{Content="全选",VerticalAlignment=VerticalAlignment.Center};
        all.Click+=(_,_)=>{checkedTasks.Clear();if(all.IsChecked==true)foreach(var d in store.Settings<SavedTask>("saved-task"))checkedTasks.Add(d.Id);RefreshTasks();};
        var f=new FrameworkElementFactory(typeof(CheckBox));f.SetValue(FrameworkElement.TagProperty,"TaskSelection");f.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);f.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
        f.AddHandler(FrameworkElement.LoadedEvent,new RoutedEventHandler((sender,_)=>{var box=(CheckBox)sender;if(box.DataContext is TaskRecord row)box.IsChecked=checkedTasks.Contains(store.DefinitionForRun(row.Id).Id);}));
        f.AddHandler(CheckBox.ClickEvent,new RoutedEventHandler((sender,_)=>{var box=(CheckBox)sender;if(box.DataContext is not TaskRecord row)return;var id=store.DefinitionForRun(row.Id).Id;if(box.IsChecked==true)checkedTasks.Add(id);else checkedTasks.Remove(id);}));
        jobs.Columns.Add(new DataGridTemplateColumn{Header=all,Width=50,CellTemplate=new DataTemplate{VisualTree=f}});
    }
    private void BuildRowActions()
    {
        var panel=new FrameworkElementFactory(typeof(StackPanel));panel.SetValue(StackPanel.OrientationProperty,Orientation.Horizontal);
        foreach(var name in new[]{"启动/继续","停止","删除","更多 ▾"})
        {
            var button=new FrameworkElementFactory(typeof(Button));button.SetValue(ContentControl.ContentProperty,name);button.SetValue(Control.PaddingProperty,new Thickness(8,4,8,4));button.SetValue(FrameworkElement.MarginProperty,new Thickness(2));
            button.AddHandler(System.Windows.Controls.Button.ClickEvent,new RoutedEventHandler(async(sender,args)=>
            {
                args.Handled=true;var b=(Button)sender;if(b.DataContext is not TaskRecord row)return;
                if(name=="更多 ▾"){RowMenu(b,row);return;}
                await Guard(name,async()=>{jobs.SelectedItem=row;if(name=="启动/继续")await StartRows([row]);else if(name=="停止")await StopRows([row]);else await DeleteRows([row]);});
            }));panel.AppendChild(button);
        }
        jobs.Columns.Add(new DataGridTemplateColumn{Header="任务操作",Width=290,CellTemplate=new DataTemplate{VisualTree=panel}});
    }
    private void RowMenu(Button button,TaskRecord row)
    {
        var menu=new ContextMenu{PlacementTarget=button};
        void Add(string name,Func<Task> action){var item=new MenuItem{Header=name};item.Click+=async(_,_)=>await Guard(name,()=>{jobs.SelectedItem=row;return action();});menu.Items.Add(item);}
        Add("定时设置",EditSchedule);Add("编辑规则",EditRule);Add("数据库配置",RepairConnection);Add("批量 / 间隔",EditExecution);Add("执行记录",History);Add("查看本轮操作",()=>{ShowText("任务操作详情",FormatCard(row.Plan));return Task.CompletedTask;});
        button.ContextMenu=menu;menu.IsOpen=true;
    }
    private async Task StartRows(List<TaskRecord> rows)
    {
        operation?.Dispose();operation=new();var ready=new List<(TaskRecord Run,OperationPlan Plan)>();var failures=new List<string>();
        foreach(var row in rows)
        {
            if(runQueue.Contains(row.Id)||executor.ActiveId==row.Id&&executor.IsRunning)continue;
            try
            {
                var d=store.DefinitionForRun(row.Id);var plan=row.State is "已完成" or "已结束"?store.Materialize(d,DateTime.Today):row.Plan;
                await adapter.Validate(plan,operation.Token);ready.Add((row,plan));
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex){failures.Add(row.Name+"："+Safe(ex));if(rows.Count==1&&ex is ConnectionIssue issue)OpenConnection(issue.ProfileId);}
        }
        if(ready.Count==0){if(failures.Count>0)ShowText("所选任务未启动，请修复对应数据库配置",string.Join("\n\n",failures));else status.Text="所选任务已运行或在队列中。";return;}
        var text=string.Join("\n",ready.Select(x=>$"• {x.Run.Name} / {store.Profile(x.Plan.SourceId)} / {x.Run.Mode} / 截止{x.Plan.Scope.Cutoff:yyyy-MM-dd} / {(x.Run.State is "已完成" or "已结束"?"新一轮":"继续原轮次")}"));
        if(ready.Any(x=>x.Run.Pending is not null))text+="\n\n含待核对提交块：会按原快照复核，已不存在记录记为跳过。";
        text+="\n\n确认按已保存规则批量启动？直接清理没有历史副本；多个任务串行排队。";
        if(failures.Count>0)text+=$"\n有{failures.Count}项校验失败，不会启动，可在结果中查看。";
        if(MessageBox.Show(this,text,"确认启动任务",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        foreach(var item in ready)
        {
            var run=item.Run;
            try{if(run.State is "已完成" or "已结束")run=store.CreateNextRun(store.DefinitionForRun(run.Id).Id,item.Plan);if(store.Setting<ScheduleRun>("schedule-run",run.Id) is{} oldTicket)store.Save("schedule-run",run.Id,oldTicket with{Deadline=null,State="Manual"});runQueue.Enqueue(run.Id);store.Audit(run.Id,"已加入执行队列","用户确认按已保存规则执行，等待前一个任务结束。");}
            catch(Exception ex){failures.Add(run.Name+"："+Safe(ex));}
        }
        RefreshTasks();if(failures.Count>0)ShowText("部分任务未启动",string.Join("\n\n",failures));
    }
    private async Task PumpQueue()
    {
        if(pumping||busy||closing||executor.IsRunning||runQueue.Head is not{} id)return;
        pumping=true;
        try
        {
            var ticket=store.Setting<ScheduleRun>("schedule-run",id);if(ticket?.Deadline<=DateTimeOffset.UtcNow)return;
            var task=store.Task(id);await adapter.Validate(task.Plan,CancellationToken.None);
            // Stop/delete may remove this item while validation is waiting for a database.
            if(closing||busy||!runQueue.Contains(id)||executor.IsRunning)return;
            if(ticket?.Deadline<=DateTimeOffset.UtcNow)return;if(ticket?.State=="Waiting")store.Save("schedule-run",id,ticket with{State="Executing"});
            runQueue.Remove([id]);store.Audit(id,ticket?.State=="Waiting"?"定时开始":"队列开始",$"方式={task.Mode}；源={store.Profile(task.Plan.SourceId).Name}/{task.Plan.Table.FullName}；截止={task.Plan.Scope.Cutoff:yyyy-MM-dd HH:mm:ss}。");await executor.Start(id,s=>Dispatcher.BeginInvoke(new Action(()=>status.Text=s)));RefreshTasks(id);
        }
        catch(Exception ex)
        {
            if(runQueue.Contains(id))
            {
                runQueue.Remove([id]);var task=store.Task(id);if(task.State is not ("已完成" or "已结束"))store.State(id,task.ManifestHash is null?"准备中断":"已暂停",Safe(ex));store.Audit(id,"队列启动失败",Safe(ex));status.Text="排队任务未启动："+Safe(ex);
            }
        }
        finally{pumping=false;}
    }
    private async Task StopRows(List<TaskRecord> rows)
    {
        foreach(var row in rows){var d=store.DefinitionForRun(row.Id);store.HoldSchedule(d.Id);if(store.Setting<ScheduleRun>("schedule-run",row.Id) is{} t)store.Save("schedule-run",row.Id,t with{State="Blocked"});}
        var ids=rows.Select(x=>x.Id).ToList();runQueue.Remove(ids);
        if(executor.ActiveId is{} active&&ids.Contains(active)&&executor.IsRunning){executor.Pause();while(executor.IsRunning)await Task.Delay(100);}
        foreach(var row in rows){var current=store.Task(row.Id);if(current.State is not ("已完成" or "已结束"))store.State(row.Id,current.ManifestHash is null?"准备中断":"已暂停");store.Audit(row.Id,"用户停止","已移出队列；已提交数据和断点保留，再次启动才会继续。");}RefreshTasks();
    }
    private async Task DeleteRows(List<TaskRecord> rows)
    {
        if(MessageBox.Show(this,"确定删除以下任务？\n"+string.Join("\n",rows.Select(x=>"• "+x.Name))+"\n\n运行中的任务会先停止。删除规则、轮次和本地候选断点，历史审计保留；不会删除业务库、历史表或撤销已提交清理。", "删除任务",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        await StopRows(rows);var ids=rows.Select(t=>store.DefinitionForRun(t.Id).Id).Distinct().ToList();store.DeleteSavedTasks(ids);foreach(var id in ids)checkedTasks.Remove(id);RefreshTasks();
    }
}

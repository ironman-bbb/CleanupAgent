using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Cleanup.Core;
namespace Cleanup.Desktop;
public sealed partial class MainWindow
{
    private void OpenConnection(string id)
    {
        tabs.SelectedIndex=2;
        if(tabs.Items[3] is TabItem item&&item.Content is TabControl config)config.SelectedIndex=0;
        editingDbId=id;dbProfiles.SelectedItem=store.Settings<DbProfile>("database").FirstOrDefault(p=>p.Id==id);
        status.Text="请修改此任务绑定的连接，保存并测试成功后，返回任务页继续。";
    }
    private Task RepairConnection()
    {
        var plan=store.DefinitionForRun(SelectedTask().Id).Rule;
        if(plan.ArchiveId is null||plan.ArchiveId==plan.SourceId){OpenConnection(plan.SourceId);return Task.CompletedTask;}
        var choice=new StackPanel{Margin=new Thickness(18)};var window=new Window{Owner=this,Title="选择要修复的绑定连接",Width=650,SizeToContent=SizeToContent.Height,Content=choice,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        foreach(var pair in new[]{("源数据库",plan.SourceId),("归档数据库",plan.ArchiveId)})
        {
            var profile=store.Settings<DbProfile>("database").FirstOrDefault(p=>p.Id==pair.Item2);var button=new Button{Content=pair.Item1+"："+(profile?.ToString()??"配置缺失")};choice.Children.Add(button);button.Click+=(_,_)=>{window.Close();OpenConnection(pair.Item2);};
        }
        window.ShowDialog();return Task.CompletedTask;
    }
    private Task EditExecution()
    {
        var t=SelectedTask();var options=store.ExecutionSettings(t.Id);var panel=new StackPanel{Margin=new Thickness(18)};panel.Children.Add(Label("仅调整本轮速度参数，不改变筛选条件和断点。长期默认值请在编辑规则中设置。"));
        panel.Children.Add(Label("每批处理行数100–1,000,000"));var batch=new TextBox{Text=options.BatchSize.ToString()};panel.Children.Add(batch);panel.Children.Add(Label("间隔秒1–3600"));var delay=new TextBox{Text=(options.DelayMs/1000).ToString()};panel.Children.Add(delay);var save=new Button{Content="保存，下一提交块生效"};panel.Children.Add(save);
        var window=new Window{Owner=this,Title="调整本轮批量与间隔",Width=620,SizeToContent=SizeToContent.Height,Content=panel,WindowStartupLocation=WindowStartupLocation.CenterOwner};save.Click+=(_,_)=>{try{store.UpdateExecutionSettings(t.Id,new(int.Parse(batch.Text),checked(int.Parse(delay.Text)*1000)));window.Close();}catch(Exception ex){MessageBox.Show(window,Safe(ex));}};window.ShowDialog();return Task.CompletedTask;
    }
    private Task History()
    {
        var d=store.DefinitionForRun(SelectedTask().Id);var rows=store.Runs(d.Id);
        ShowText(d.Name+" · 执行记录",string.Join("\n\n",rows.Select(t=>$"{t.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {t.State}\n截止 {t.Plan.Scope.Cutoff:yyyy-MM-dd HH:mm:ss} · 检查 {t.Cursor:N0}/{t.Total:N0} · 清理 {t.Deleted:N0} · 归档 {t.Archived:N0} · 跳过 {t.Skipped:N0}\n{t.Error}\n轮次 {t.Id}\n最近事件：\n"+string.Join("\n",store.Events(t.Id).Select(e=>$"{e.Time}  {e.Event}  {e.Detail}"))))+"\n\n累计清理："+rows.Sum(t=>t.Deleted).ToString("N0"));return Task.CompletedTask;
    }
    private Task EditRule()
    {
        if(executor.IsRunning)throw new InvalidOperationException("请先暂停执行再修改规则。");
        var run=SelectedTask();var d=store.DefinitionForRun(run.Id);var p=d.Rule;
        var panel=new StackPanel{Margin=new Thickness(18)};
        TextBox Field(string label,string value){panel.Children.Add(Label(label));var box=new TextBox{Text=value};panel.Children.Add(box);return box;}
        panel.Children.Add(Label("规则保存后用于新一轮；旧轮次和进度保留。重启后绑定自动恢复。"));
        var name=Field("任务名称",d.Name);var sourceName=store.Profile(p.SourceId).ToString();panel.Children.Add(Label("固定源连接："+sourceName+" / "+p.Table.FullName));
        var time=Field("业务时间字段",p.Scope.TimeField);
        var retain=Field("保留最近天数（0表示使用固定截止日期；每轮重新计算，续跑不改变）",d.RetainDays.ToString());
        var cutoff=Field("固定截止日期 yyyy-MM-dd（不含）",p.Scope.Cutoff.ToString("yyyy-MM-dd"));
        var mode=new ComboBox{ItemsSource=new[]{"直接清理","归档后清理"},SelectedIndex=p.Mode==CleanupMode.DeleteOnly?0:1};panel.Children.Add(Label("治理方式"));panel.Children.Add(mode);
        var target=new ComboBox{ItemsSource=store.Settings<DbProfile>("database")};target.SelectedItem=store.Settings<DbProfile>("database").FirstOrDefault(x=>x.Id==(p.ArchiveId??p.SourceId));panel.Children.Add(Label("归档目标连接"));panel.Children.Add(target);
        var schema=Field("归档架构 / MySQL库名",p.ArchiveSchema);var table=Field("历史表名",p.ArchiveTable);
        var batch=Field("每批处理行数 100–1,000,000",p.BatchSize.ToString());var delay=Field("批量间隔秒 1–3600",(p.DelayMs/1000).ToString());
        panel.Children.Add(Label("仅按业务时间字段与截止日期处理；时间为空的记录不处理。"));
        if(p.Scope.Conditions.Count+p.Scope.Preserve.Count>0)panel.Children.Add(Label("此旧规则含额外条件。保存时将明确确认转换为仅按时间处理，并结束旧轮次；取消则原规则不变。"));
        var save=new Button{Content="核对并保存规则（不执行）"};panel.Children.Add(save);
        var window=new Window{Owner=this,Title="编辑长期任务规则",Width=820,Height=780,Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},WindowStartupLocation=WindowStartupLocation.CenterOwner};
        save.Click+=async(_,_)=>
        {
            save.IsEnabled=false;
            try
            {
                if(!int.TryParse(retain.Text,out var days)||days is <0 or >36500)throw new InvalidOperationException("保留天数需为0–36500。");
                var sourceProfile=store.Profile(p.SourceId);var archiveProfile=mode.SelectedIndex==1?target.SelectedItem as DbProfile:null;if(mode.SelectedIndex==1&&archiveProfile is null)throw new InvalidOperationException("请选择归档连接。");
                var plan=p with{SourceFingerprint=sourceProfile.Fingerprint,SourceIdentity=await adapter.Identity(sourceProfile,CancellationToken.None),Table=await adapter.Inspect(sourceProfile,p.Table.Schema,p.Table.Name,CancellationToken.None),Scope=new(time.Text.Trim(),days>0?DateTime.Today.AddDays(-days):DateTime.ParseExact(cutoff.Text.Trim(),"yyyy-MM-dd",CultureInfo.InvariantCulture),[],[]),Mode=mode.SelectedIndex==0?CleanupMode.DeleteOnly:CleanupMode.ArchiveThenDelete,ArchiveId=archiveProfile?.Id,ArchiveFingerprint=archiveProfile?.Fingerprint,ArchiveIdentity=archiveProfile is null?null:await adapter.Identity(archiveProfile,CancellationToken.None),ArchiveSchema=schema.Text.Trim(),ArchiveTable=table.Text.Trim(),BatchSize=int.Parse(batch.Text),DelayMs=checked(int.Parse(delay.Text)*1000)};
                await adapter.Validate(plan,CancellationToken.None);
                var change=!DatabaseIdentity.Same(sourceProfile,p.SourceIdentity,plan.SourceIdentity)||plan.Table.Hash!=p.Table.Hash||plan.ArchiveId!=p.ArchiveId||(archiveProfile is not null&&!DatabaseIdentity.Same(archiveProfile,p.ArchiveIdentity,plan.ArchiveIdentity))?"数据库身份或表结构发生变化；确认新绑定后仅可开始新一轮，不能套用旧断点。\n\n":"";
                if(MessageBox.Show(window,change+(p.Scope.Conditions.Count+p.Scope.Preserve.Count>0?"注意：将移除旧规则中的处理条件和保留条件，仅按时间处理，可能扩大命中范围。\n\n":"")+FormatCard(plan)+"\n\n保存新规则并结束未完成旧轮次？不会立即执行。","确认任务规则",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                store.UpdateDefinition(d with{Name=name.Text.Trim(),Rule=plan,RetainDays=days,RetainMonths=0});RefreshTasks(run.Id);window.Close();
            }
            catch(ConnectionIssue issue){MessageBox.Show(window,Safe(issue));window.Close();OpenConnection(issue.ProfileId);}
            catch(Exception ex){MessageBox.Show(window,Safe(ex),"规则未保存");}
            finally{save.IsEnabled=true;}
        };
        window.ShowDialog();return Task.CompletedTask;
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Cleanup.Core;
namespace Cleanup.Desktop;
public sealed partial class MainWindow
{
    private DateTimeOffset scheduleChecked=DateTimeOffset.UtcNow;
    private bool scheduling;
    private string ScheduleLabel(SavedTask d)
    {
        var s=store.Setting<DailySchedule>("daily-schedule",d.Id);if(s is null||!s.Enabled)return "定时：未启用";
        if(s.Revision!=d.Revision)return "定时：规则已修改，需重新确认";if(s.ManualHold)return "定时：人工/异常挂起，请到定时设置重新启用";
        var next=ScheduleClock.Next(s,DateTimeOffset.UtcNow);return $"定时：每天{s.Start:HH:mm}，{s.TimeZoneId}；下次{TimeZoneInfo.ConvertTime(next,TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId)):yyyy-MM-dd HH:mm}；"+(s.End is{} end?$"窗口停止{end:HH:mm}":"无停止窗口");
    }
    private Task EditSchedule()
    {
        if(executor.IsRunning||pumping)throw new InvalidOperationException("请先停止正在执行/启动的任务，再配置定时规则。");
        var row=SelectedTask();var d=store.DefinitionForRun(row.Id);var old=store.Setting<DailySchedule>("daily-schedule",d.Id);
        var panel=new StackPanel{Margin=new Thickness(20)};
        var enabled=new CheckBox{Content="启用每天定时执行",IsChecked=old?.Enabled??false};panel.Children.Add(enabled);
        TextBox Field(string title,string value){panel.Children.Add(Label(title));var box=new TextBox{Text=value};panel.Children.Add(box);return box;}
        var start=Field("每天开始 HH:mm",old?.Start.ToString("HH:mm")??"02:00");var end=Field("停止 HH:mm（可留空，跨午夜填写次日时间）",old?.End?.ToString("HH:mm")??"06:00");
        var months=Field("保留最近自然月数（3=处理3个月以前；0=沿用当前时间策略）",d.RetainMonths.ToString()=="0"?"3":d.RetainMonths.ToString());
        var zone=Field("业务时区 Windows ID",old?.TimeZoneId??"China Standard Time");
        panel.Children.Add(Label($"沿用任务批量{d.Rule.BatchSize:N0}条、间隔{d.Rule.DelayMs/1000}秒；本轮速度调整仍优先生效。"));
        panel.Children.Add(Label("程序关闭不运行、不补跑。窗口到期后下次续跑原轮；人工停止或异常需重新启用。保存启用即授权按此规则定时清理/归档后清理，不再逐次弹确认。修改规则后须重新确认定时配置。"));
        var save=new Button{Content="核对并保存定时配置"};panel.Children.Add(save);
        var window=new Window{Owner=this,Title=d.Name+" · 定时设置",Width=740,SizeToContent=SizeToContent.Height,Content=panel,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        save.Click+=(_,_)=>
        {
            try
            {
                var begin=TimeOnly.ParseExact(start.Text.Trim(),"HH:mm",CultureInfo.InvariantCulture);TimeOnly? finish=string.IsNullOrWhiteSpace(end.Text)?null:TimeOnly.ParseExact(end.Text.Trim(),"HH:mm",CultureInfo.InvariantCulture);
                var count=int.Parse(months.Text);if(count is <0 or >1200)throw new InvalidOperationException("自然月数0–1200。");var tz=TimeZoneInfo.FindSystemTimeZoneById(zone.Text.Trim());if(begin==finish)throw new InvalidOperationException("开始与停止时间不能相同。");
                var change=enabled.IsChecked==true&&count!=d.RetainMonths;
                if(change&&store.Runs(d.Id).Any(t=>t.Pending is not null))throw new InvalidOperationException("先复核原轮次待确认提交块，再修改时间策略。");
                var local=TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow,tz).DateTime;
                var rule=change?d with{RetainMonths=count,RetainDays=count>0?0:d.RetainDays,Rule=d.Rule with{Scope=d.Rule.Scope with{Cutoff=count>0?local.Date.AddMonths(-count):d.Rule.Scope.Cutoff}}}:d;
                var date=store.Materialize(rule,local).Scope.Cutoff;
                if(enabled.IsChecked==true&&MessageBox.Show(window,$"任务：{d.Name}\n方式：{row.Mode}\n每天{begin:HH:mm}；时区{tz.Id}\n{(count>0?$"保留最近{count}个自然月":"沿用当前时间策略")}；当前计算截止{date:yyyy-MM-dd}\n每批{d.Rule.BatchSize:N0}条，间隔{d.Rule.DelayMs/1000}秒\n"+(change?"时间策略变更会结束未完成旧轮次，新一轮按新范围执行。\n":"")+"确认启用自动执行？", "确认定时清理",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                if(change){store.UpdateDefinition(rule);d=store.Definition(d.Id);}
                store.SaveSchedule(new(d.Id,enabled.IsChecked==true,begin,finish,tz.Id,d.Revision));store.Audit(row.Id,"定时配置已保存",$"每天{begin:HH:mm}；停止{finish}；时区{tz.Id}；启用{enabled.IsChecked}");window.Close();RefreshTasks();
            }
            catch(Exception ex){MessageBox.Show(window,Safe(ex),"未保存定时配置");}
        };
        window.ShowDialog();return Task.CompletedTask;
    }
    private async Task TickSchedules()
    {
        if(scheduling||closing)return;scheduling=true;
        try
        {
            var now=DateTimeOffset.UtcNow;
            foreach(var ticket in store.Settings<ScheduleRun>("schedule-run"))
            {
                var run=store.Task(ticket.RunId);
                if(run.State is "已完成" or "已结束"){if(ticket.State!="Done"){store.Save("schedule-run",run.Id,ticket with{State="Done"});store.Audit(run.Id,"定时轮次结束",$"状态={run.State}；清理={run.Deleted:N0}；归档={run.Archived:N0}；跳过={run.Skipped:N0}。");}continue;}
                if(ticket.State=="WindowStopping"&&!executor.IsRunning)
                {
                    store.Save("schedule-run",run.Id,ticket with{State=run.Pending is null?"WindowPaused":"Blocked"});store.Audit(run.Id,run.Pending is null?"定时窗口暂停":"定时待人工复核",$"断点={run.Cursor:N0}/{run.Total:N0}；待复核批次={(run.Pending is null?"无":"有")}。");
                    if(run.Pending is not null)store.HoldSchedule(ticket.TaskId);continue;
                }
                if(ticket.State=="Executing"&&!run.Running&&run.State is not ("待执行" or "已完成" or "已结束"))
                {store.Save("schedule-run",run.Id,ticket with{State="Blocked"});store.HoldSchedule(ticket.TaskId);store.Audit(run.Id,"定时异常挂起",$"执行状态={run.State}；断点={run.Cursor:N0}/{run.Total:N0}；需人工核对。");continue;}
                if(ticket.Deadline<=now&&ticket.State is "Waiting" or "Executing")
                {
                    runQueue.Remove([run.Id]);
                    if(executor.IsRunning&&executor.ActiveId==run.Id){store.Save("schedule-run",run.Id,ticket with{State="WindowStopping"});executor.Pause();}
                    else if(run.State is not ("已完成" or "已结束")){store.Save("schedule-run",run.Id,ticket with{State="WindowPaused"});store.State(run.Id,run.ManifestHash is null?"准备中断":"已暂停","执行窗口到期，下一次定时从原断点继续。");}
                    store.Audit(run.Id,"执行窗口到期","不再启动下一批，当前批结束后保存断点。");
                }
            }
            if(busy||pumping)return;
            var after=scheduleChecked;scheduleChecked=now;
            foreach(var s in store.Settings<DailySchedule>("daily-schedule"))
            {
                var due=ScheduleClock.Due(s,after,now);if(due is null)continue;var d=store.Definition(s.TaskId);var row=store.Runs(d.Id).First();
                if(s.Revision!=d.Revision){store.HoldSchedule(d.Id);store.Audit(row.Id,"定时未执行","规则版本变化，请重新确认定时设置。");continue;}
                if(!store.ClaimSlot(s,due.Value))continue;var deadline=ScheduleClock.Deadline(s,due.Value);
                if(deadline<=now){store.Audit(row.Id,"定时已错过","窗口已结束，不补跑。");continue;}
                if(row.Running||runQueue.Contains(row.Id)){store.Audit(row.Id,"定时未重复启动","上一轮仍在运行或队列中。");continue;}
                var previous=store.Setting<ScheduleRun>("schedule-run",row.Id);
                var terminal=row.State is "已完成" or "已结束";
                if(!terminal&&row.State=="待执行"&&row.Pending is null&&previous is null){store.State(row.Id,"已结束","首次定时触发，使用当前时间策略建立新一轮。");terminal=true;}
                if(!terminal&&(row.Pending is not null||previous?.State!="WindowPaused")){store.HoldSchedule(d.Id);store.Audit(row.Id,"定时需人工处理","有未完成非窗口暂停轮次或待确认快照，请手动继续/核对。");continue;}
                if(terminal){var local=TimeZoneInfo.ConvertTime(due.Value,TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId)).DateTime;var plan=store.Materialize(d,local);row=store.CreateNextRun(d.Id,plan,local);}
                store.Save("schedule-run",row.Id,new ScheduleRun(row.Id,d.Id,deadline,"Waiting"));runQueue.Enqueue(row.Id);store.Audit(row.Id,"定时触发",$"时刻{due:O}；截止{row.Plan.Scope.Cutoff:yyyy-MM-dd}；本轮批次/间隔复用任务配置。");
            }
            await Task.CompletedTask;
        }
        finally{scheduling=false;}
    }
}

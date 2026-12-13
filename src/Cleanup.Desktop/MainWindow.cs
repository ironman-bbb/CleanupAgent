using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Cleanup.Core;
namespace Cleanup.Desktop;
public sealed partial class MainWindow:Window
{
    private readonly Store store;private readonly DatabaseAdapter adapter;private readonly Executor executor;private readonly Agent agent;
    private readonly HttpClient http=new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=Timeout.InfiniteTimeSpan};
    private readonly TabControl tabs=new();private readonly TextBlock status=new(){Text="就绪 · 先配置数据库和模型。",TextWrapping=TextWrapping.Wrap};
    private readonly ComboBox source=new(),tables=new(),archive=new(),assistantModel=new(){MinWidth=180,DisplayMemberPath="Name"};private readonly TextBox question=new(){Height=80,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap},chat=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto},card=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly CheckBox allowAiData=new(){Content="允许本次AI讨论读取少量字段值（默认不读取业务数据）",Margin=new Thickness(4)};
    private readonly List<ChatMessage> messages=[];private int draftRetainDays;private OperationPlan? draft;private string? draftCardHash;private CancellationTokenSource? operation;private bool busy,closing,allowClose;
    private readonly DataGrid jobs=new(){AutoGenerateColumns=false},events=new(){AutoGenerateColumns=false};private readonly ProgressBar largeProgress=new(){Minimum=0,Maximum=100,Height=24};private readonly TextBlock taskTitle=new(){FontSize=21},taskProgress=new(){FontSize=17},taskNumbers=new(),taskInfo=new(){TextWrapping=TextWrapping.Wrap};
    private readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(1)};
    private ComboBox dbProfiles=null!,dbKind=null!;private TextBox dbName=null!,dbHost=null!,dbPort=null!,dbDatabase=null!,dbUser=null!;private PasswordBox dbPassword=null!;private CheckBox integrated=null!,trust=null!;private string? editingDbId;
    private TextBox aiName=null!,aiUrl=null!,aiModel=null!,aiTimeout=null!;private PasswordBox aiKey=null!;private CheckBox aiMetadata=null!;private DataGrid backupGrid=null!;private List<AiConnection> backups=[];
    public MainWindow(Store store)
    {
        this.store=store;adapter=new(store);executor=new(store);agent=new(store,http);store.Recover();store.MigrateSavedTasks();Title="数据库清理助手 · Cleanup Agent";Width=1280;Height=880;MinWidth=1000;MinHeight=720;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        var root=new Grid{Margin=new Thickness(22)};root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});root.RowDefinitions.Add(new(){Height=GridLength.Auto});Content=root;
        var header=new Border{Background=Brushes.White,CornerRadius=new CornerRadius(10),BorderBrush=new SolidColorBrush(Color.FromRgb(220,229,240)),BorderThickness=new Thickness(1),Padding=new Thickness(20,15,20,15),Margin=new Thickness(0,0,0,14)};
        var head=new DockPanel();var subtitle=new TextBlock{Text="数据库连接  /  业务查询  /  定时治理",Foreground=new SolidColorBrush(Color.FromRgb(96,112,134)),VerticalAlignment=VerticalAlignment.Center};DockPanel.SetDock(subtitle,Dock.Right);head.Children.Add(subtitle);head.Children.Add(new TextBlock{Text="数据库工作台",FontSize=25,FontWeight=FontWeights.SemiBold,Foreground=new SolidColorBrush(Color.FromRgb(23,36,59))});header.Child=head;root.Children.Add(header);
        Grid.SetRow(tabs,1);root.Children.Add(tabs);Grid.SetRow(status,2);status.Margin=new Thickness(0,12,0,0);root.Children.Add(status);
        BuildAssistant();BuildTasks();BuildBusinessQuery();BuildConfiguration();LoadProfiles();LoadAi();RefreshTasks();
        source.SelectionChanged+=(_,_)=>{tables.ItemsSource=null;ClearDiscussion();archive.SelectedItem=source.SelectedItem;};tables.SelectionChanged+=(_,_)=>ClearDiscussion();archive.SelectionChanged+=(_,_)=>{draft=null;draftCardHash=null;card.Text="归档连接已变更，请重新让Agent生成操作卡。";};
        timer.Tick+=async(_,_)=>{try{await TickSchedules();RefreshTasks();await PumpQueue();}catch{status.Text="任务刷新失败，请检查本地任务存储。";}};timer.Start();Closing+=OnClosing;Closed+=(_,_)=>{timer.Stop();http.Dispose();operation?.Dispose();};
    }
    private static TextBlock Label(string text)=>new(){Text=text,Margin=new Thickness(0,6,0,3),TextWrapping=TextWrapping.Wrap,Foreground=new SolidColorBrush(Color.FromRgb(68,83,106))};
    private Button Button(Panel parent,string title,Func<Task> action){var b=new Button{Content=title};b.Click+=async(_,_)=>await Guard(title,action);parent.Children.Add(b);return b;}
    private async Task Guard(string text,Func<Task> action)
    {
        if(busy||closing){status.Text="当前操作进行中，可取消；执行任务请在任务页暂停。";return;}busy=true;source.IsEnabled=false;tables.IsEnabled=false;archive.IsEnabled=false;allowAiData.IsEnabled=false;status.Text=text;
        try{await action();if(!closing)status.Text="完成 · "+text;}catch(OperationCanceledException){status.Text="操作已取消。";}catch(Exception ex){var message=Safe(ex);status.Text=message;if(!closing)MessageBox.Show(this,message,"操作未完成",MessageBoxButton.OK,MessageBoxImage.Information);}finally{busy=false;source.IsEnabled=true;tables.IsEnabled=true;archive.IsEnabled=true;allowAiData.IsEnabled=true;}
    }
    private string Safe(Exception ex)
    {
        var text=ex is InvalidOperationException or InvalidDataException or FormatException or IOException or ModelException?ex.Message:$"{ex.GetType().Name}：请检查连接、权限、配置及任务记录。";
        foreach(var id in store.Settings<DbProfile>("database").Select(p=>p.Id).Concat(backups.Select(b=>b.SecretId)).Append("ai-main")){try{var secret=store.Secret(id);if(secret.Length>0)text=text.Replace(secret,"[已隐藏]");}catch{}}return text;
    }
    private void BuildAssistant()
    {
        var grid=new Grid{Margin=new Thickness(16)};grid.RowDefinitions.Add(new(){Height=GridLength.Auto});grid.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});tabs.Items.Add(new TabItem{Header="数据库助手",Content=grid});
        var top=new Grid();for(var i=0;i<3;i++)top.ColumnDefinitions.Add(new());top.ColumnDefinitions.Add(new(){Width=GridLength.Auto});grid.Children.Add(top);
        void Picker(int col,string label,ComboBox box){var p=new StackPanel{Margin=new Thickness(0,0,12,0)};Grid.SetColumn(p,col);p.Children.Add(Label(label));p.Children.Add(box);top.Children.Add(p);}Picker(0,"源数据库",source);Picker(1,"源表",tables);Picker(2,"归档数据库（默认同库）",archive);var scan=new StackPanel{VerticalAlignment=VerticalAlignment.Bottom};Grid.SetColumn(scan,3);Button(scan,"读取表",async()=>{var p=SelectedSource();operation?.Dispose();operation=new();tables.ItemsSource=await adapter.Tables(p,operation.Token);});top.Children.Add(scan);
        var body=new Grid();body.ColumnDefinitions.Add(new());body.ColumnDefinitions.Add(new());Grid.SetRow(body,1);grid.Children.Add(body);
        var left=new Grid{Margin=new Thickness(0,0,12,0)};left.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});left.RowDefinitions.Add(new(){Height=GridLength.Auto});left.RowDefinitions.Add(new(){Height=GridLength.Auto});left.RowDefinitions.Add(new(){Height=GridLength.Auto});body.Children.Add(left);left.Children.Add(chat);Grid.SetRow(question,1);left.Children.Add(question);Grid.SetRow(allowAiData,2);left.Children.Add(allowAiData);var send=new WrapPanel();Grid.SetRow(send,3);left.Children.Add(send);send.Children.Add(Label("使用模型"));send.Children.Add(assistantModel);Button(send,"发送",Send);var cancel=new Button{Content="取消请求",Background=Brushes.SlateGray};cancel.Click+=(_,_)=>operation?.Cancel();send.Children.Add(cancel);Button(send,"新建讨论",()=>{ClearDiscussion();return Task.CompletedTask;});
        var right=new DockPanel();Grid.SetColumn(right,1);body.Children.Add(right);var title=Label("待执行操作 · 只有你确认后才写入数据库");title.FontWeight=FontWeights.Bold;DockPanel.SetDock(title,Dock.Top);right.Children.Add(title);var tools=new WrapPanel();DockPanel.SetDock(tools,Dock.Bottom);right.Children.Add(tools);
        Button(tools,"查看本地样本",async()=>{var p=CurrentDraft();if(MessageBox.Show(this,"仅在本机展示最多20条命中记录，不发送AI。是否展示？","本地样本",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;operation?.Dispose();operation=new();var text=await adapter.Count(p,true,operation.Token);ShowText("本地样本",text);});
        Button(tools,"查看执行SQL",()=>{var p=CurrentDraft();var db=store.Profile(p.SourceId);var f=DatabaseAdapter.Compile(db.Kind,p.Table,p.Scope);ShowText("执行SQL（只读）",$"SELECT 主键 FROM {DatabaseAdapter.Target(db.Kind,p.Table.Schema,p.Table.Name)} WHERE {f.Sql} ORDER BY 主键\n\n参数：\n"+string.Join("\n",f.Parameters.Select(a=>a.Name+" = "+Convert.ToString(a.Value)))+"\n\n后台按固定候选主键及完整行原值条件清理，归档模式先写入并校验。不是直接执行模型输出的任意SQL。");return Task.CompletedTask;});
        Button(tools,"确认并执行",Confirm);Button(tools,"手动填写",Manual);right.Children.Add(card);ClearDiscussion();
    }
    private DbProfile SelectedSource()=>source.SelectedItem as DbProfile??throw new InvalidOperationException("请先在配置页保存连接，并选择源数据库。");
    private (string Schema,string Name) SelectedTable(){var value=tables.SelectedItem as string??throw new InvalidOperationException("请读取并选择源表。");var dot=value.IndexOf('.');if(dot<1)throw new InvalidOperationException("表名格式无效。");return(value[..dot],value[(dot+1)..]);}
    private OperationPlan CurrentDraft(){if(draft is null||draft.Hash!=draftCardHash)throw new InvalidOperationException("请先生成有效操作卡。");if(!string.IsNullOrWhiteSpace(question.Text))throw new InvalidOperationException("有尚未发送的意见，请先发送，或清空后核对当前操作卡。");if(draft.SourceId!=SelectedSource().Id)throw new InvalidOperationException("当前源连接已改变，请重新分析。");return draft;}
    private void ClearDiscussion(){messages.Clear();draftRetainDays=0;draft=null;draftCardHash=null;question.Clear();chat.Text="你可以直接说：把设备日志中超过180天的数据直接清理；或把超过180天的历史记录归档后清理。Agent会实际检查表结构，缺少时间字段或日期时继续询问。";card.Text="在左侧说明处理要求，操作卡将显示在这里。\n\n未确认前，不建历史表、不写归档、不删除源数据。";}
    private async Task Send()
    {
        var sourceProfile=SelectedSource();var table=SelectedTable();var text=question.Text.Trim();if(text.Length==0)throw new InvalidOperationException("请输入处理要求或补充意见。");
        operation?.Dispose();operation=new();var prior=messages.ToList();if(draft is not null)prior.Add(new("assistant","当前待修订操作卡："+Codec.Write(draft)));draft=null;draftCardHash=null;card.Text="Agent正在实际查库和分析；尚未执行清理。";
        chat.AppendText("\n\n你："+text);var reply=await agent.Chat(sourceProfile,table.Schema,table.Name,(archive.SelectedItem as DbProfile)?.Id,prior,text,allowAiData.IsChecked==true,s=>Dispatcher.Invoke(()=>status.Text=s),operation.Token,(assistantModel.SelectedItem as AiConnection)?.SecretId);
        messages.Add(new("user",text));messages.Add(new("assistant",reply.Text));chat.AppendText("\n\nAI："+reply.Text);chat.ScrollToEnd();question.Clear();draft=reply.Plan;draftRetainDays=reply.RetainDays;draftCardHash=draft?.Hash;RenderCard();
    }
    private void RenderCard()
    {
        if(draft is not{} p){card.Text="本轮没有生成操作卡。请回答Agent的问题，或手动填写操作。";return;}card.Text=FormatCard(p);
    }
    private string FormatCard(OperationPlan p)
    {
        var db=store.Profile(p.SourceId);var destination=p.ArchiveId is null?null:store.Profile(p.ArchiveId);
        string Conditions(List<Filter> filters)=>filters.Count==0?"无":string.Join("\n",filters.Select(f=>$"• {f.Field} {f.Operator} {string.Join("、",f.Values)}"));
        return $"操作：{(p.Mode==CleanupMode.DeleteOnly?"直接清理（没有归档副本）":"归档后清理")}\n\n连接：{db.Name} / {db.Host} / {db.Database}\n源表：{p.Table.FullName}\n时间条件：{p.Scope.TimeField} < {p.Scope.Cutoff:yyyy-MM-dd HH:mm:ss}（不含截止时刻，源库业务时间）{(p.Scope.Conditions.Count+p.Scope.Preserve.Count>0?"\n\n旧规则附加条件（继续本轮时保留）：\n"+Conditions(p.Scope.Conditions)+"\n保留：\n"+Conditions(p.Scope.Preserve):"")}\n\n时间为空不处理；新规则仅按时间范围处理。\n\n归档目标：{(destination is null?"不归档":destination.Name+" / "+p.ArchiveSchema+"."+p.ArchiveTable)}\n每批处理：{p.BatchSize:N0} 条；每批完成后间隔{p.DelayMs/1000}秒；快照超内存预算时明确记录缩小批量\n\n实际候选数量将在准备清单时确定。准备和统计不是同一时点。暂停不撤销已提交删除。\n操作哈希：{p.Hash}";
    }
    private async Task Confirm()
    {
        var p=CurrentDraft();if(executor.IsRunning)throw new InvalidOperationException("已有任务运行，请先到任务页暂停。");operation?.Dispose();operation=new();await adapter.Validate(p,operation.Token);
        var warning=p.Mode==CleanupMode.DeleteOnly?"这是直接清理，没有历史副本。恢复依赖你自行验证过的备份。":"将允许创建指定历史表（如不存在），归档校验后清理源记录。";
        if(MessageBox.Show(this,$"{p.Table.FullName}\n{p.Scope.TimeField} < {p.Scope.Cutoff:yyyy-MM-dd HH:mm:ss}\n{warning}\n\n我已核对操作卡中的时间范围、源库和归档目标，确认开始？","确认操作",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        var task=store.CreateSaved(p,retainDays:draftRetainDays).Run;RefreshTasks(task.Id);tabs.SelectedIndex=1;await executor.Start(task.Id,s=>Dispatcher.BeginInvoke(new Action(()=>status.Text=s)));draft=null;draftCardHash=null;card.Text="任务已创建，请到任务页查看进度。继续该任务不会重新从零处理。";
    }
    private void ShowText(string title,string text)=>new Window{Owner=this,Title=title,Width=920,Height=650,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=new TextBox{Text=text,IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Margin=new Thickness(14)}}.ShowDialog();
    private Task Manual()
    {
        var db=SelectedSource();var selected=SelectedTable();var panel=new StackPanel{Margin=new Thickness(18)};panel.Children.Add(Label("选择业务时间字段和截止日期，生成仅按时间处理的操作卡。"));var mode=new ComboBox{ItemsSource=new[]{"直接清理","归档后清理"},SelectedIndex=0};panel.Children.Add(Label("方式"));panel.Children.Add(mode);var time=new TextBox();panel.Children.Add(Label("业务时间字段"));panel.Children.Add(time);var date=new TextBox{Text=DateTime.Today.AddDays(-180).ToString("yyyy-MM-dd")};panel.Children.Add(Label("截止日期 yyyy-MM-dd（不含）"));panel.Children.Add(date);var history=new TextBox{Text=selected.Name+"_History"};panel.Children.Add(Label("历史表名"));panel.Children.Add(history);var window=new Window{Owner=this,Title="手动填写操作",Width=620,Height=520,Content=panel,WindowStartupLocation=WindowStartupLocation.CenterOwner};var create=new Button{Content="生成操作卡（不执行）"};panel.Children.Add(create);
        create.Click+=async(_,_)=>{create.IsEnabled=false;try{var shape=await adapter.Inspect(db,selected.Schema,selected.Name,CancellationToken.None);var target=archive.SelectedItem as DbProfile??db;var plan=new OperationPlan(db.Id,db.Fingerprint,await adapter.Identity(db,CancellationToken.None),shape,mode.SelectedIndex==0?CleanupMode.DeleteOnly:CleanupMode.ArchiveThenDelete,new(time.Text.Trim(),DateTime.ParseExact(date.Text.Trim(),"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),[],[]),mode.SelectedIndex==0?null:target.Id,mode.SelectedIndex==0?null:target.Fingerprint,target.Kind==EngineKind.MySql?target.Database:selected.Schema,history.Text.Trim());plan=plan with{ArchiveIdentity=plan.Mode==CleanupMode.ArchiveThenDelete?await adapter.Identity(target,CancellationToken.None):null};await adapter.Validate(plan,CancellationToken.None);draft=plan;draftRetainDays=0;draftCardHash=plan.Hash;question.Clear();RenderCard();window.Close();}catch(Exception ex){MessageBox.Show(window,Safe(ex));}finally{create.IsEnabled=true;}};
        window.ShowDialog();return Task.CompletedTask;
    }
    private void BuildTasks()
    {
        var grid=new Grid{Margin=new Thickness(16)};foreach(var height in new[]{GridLength.Auto,GridLength.Auto,new GridLength(2,GridUnitType.Star),GridLength.Auto,new GridLength(1,GridUnitType.Star)})grid.RowDefinitions.Add(new(){Height=height});tabs.Items.Add(new TabItem{Header="任务与进度",Content=grid});
        var heading=new StackPanel();heading.Children.Add(taskTitle);heading.Children.Add(largeProgress);heading.Children.Add(taskProgress);heading.Children.Add(taskNumbers);grid.Children.Add(heading);
        var bar=new WrapPanel();Grid.SetRow(bar,1);grid.Children.Add(bar);BuildBatchToolbar(bar);
        jobs.SelectionChanged+=(_,_)=>UpdateTaskDetail();Grid.SetRow(jobs,2);grid.Children.Add(jobs);BuildCheckColumn();TextColumn(jobs,"任务","Name",new DataGridLength(1,DataGridLengthUnitType.Star));TextColumn(jobs,"绑定数据库","ConnectionName",130);TextColumn(jobs,"操作","Mode",100);TextColumn(jobs,"状态","State",75);TextColumn(jobs,"排队","QueueState",60);
        var template=new DataTemplate();var progress=new FrameworkElementFactory(typeof(ProgressBar));progress.SetValue(ProgressBar.MinimumProperty,0d);progress.SetValue(ProgressBar.MaximumProperty,100d);progress.SetBinding(ProgressBar.ValueProperty,new Binding("Percent"){Mode=BindingMode.OneWay});progress.SetBinding(ProgressBar.IsIndeterminateProperty,new Binding("Preparing"){Mode=BindingMode.OneWay});progress.SetValue(FrameworkElement.HeightProperty,18d);template.VisualTree=progress;jobs.Columns.Add(new DataGridTemplateColumn{Header="检查进度",CellTemplate=template,Width=90});TextColumn(jobs,"已检查 / 总数","Progress",140);TextColumn(jobs,"已清理","Deleted",75);BuildRowActions();
        Grid.SetRow(taskInfo,3);taskInfo.Margin=new Thickness(0,12,0,8);grid.Children.Add(taskInfo);Grid.SetRow(events,4);grid.Children.Add(events);TextColumn(events,"时间(UTC)","Time",230);TextColumn(events,"事件","Event",130);TextColumn(events,"说明","Detail",new DataGridLength(1,DataGridLengthUnitType.Star));
    }
    private static void TextColumn(DataGrid grid,string title,string path,DataGridLength width)=>grid.Columns.Add(new DataGridTextColumn{Header=title,Binding=new Binding(path){Mode=BindingMode.OneWay},Width=width});
    private TaskRecord SelectedTask()=>jobs.SelectedItem as TaskRecord??throw new InvalidOperationException("请选择任务。");
    private void RefreshTasks(string? select=null){select??=(jobs.SelectedItem as TaskRecord)?.Id;var list=store.LatestRuns().Select(t=>t with{QueueState=runQueue.Contains(t.Id)?"等待执行":""}).ToList();jobs.ItemsSource=list;jobs.SelectedItem=list.FirstOrDefault(t=>t.Id==select)??list.FirstOrDefault();UpdateTaskDetail();}
    private void UpdateTaskDetail()
    {
        if(jobs.SelectedItem is not TaskRecord t){largeProgress.Value=0;largeProgress.IsIndeterminate=false;taskNumbers.Text="";taskInfo.Text="";events.ItemsSource=null;taskTitle.Text="暂无任务";taskProgress.Text="在助手页确认操作后，进度将在这里显示。";return;}
        var definition=store.DefinitionForRun(t.Id);taskTitle.Text=definition.Name+" · "+t.State;largeProgress.Value=t.Percent;largeProgress.IsIndeterminate=t.Preparing;taskProgress.Text=t.Preparing?$"正在准备范围：已记录 {t.Total:N0} 个候选主键，尚未清理。":$"已检查 {t.Cursor:N0} / {t.Total:N0} 条 · {t.Percent:N1}%";
        taskNumbers.Text=$"累计清理 {store.Runs(definition.Id).Sum(x=>x.Deleted):N0} · 本轮已清理 {t.Deleted:N0} · 已校验归档快照 {t.Archived:N0} · 跳过 {t.Skipped:N0}（跳过不算删除成功）";taskInfo.Text=$"任务 {t.Id} · 截止 {t.Plan.Scope.Cutoff:yyyy-MM-dd HH:mm:ss}\n"+(t.Error??(t.State=="已完成"?"本轮已完成，可沿用保存规则再次执行。":"断点自动保存。重新打开程序后点击继续，从保存的进度接着处理。"));
        taskInfo.Text+="\n"+ScheduleLabel(definition);events.ItemsSource=store.Events(t.Id);
    }
    private async Task Continue()
    {
        var t=SelectedTask();operation?.Dispose();operation=new();
        try
        {
            if(t.State is "已完成" or "已结束")
            {
                var definition=store.DefinitionForRun(t.Id);var plan=store.Materialize(definition,DateTime.Today);await adapter.Validate(plan,operation.Token);
                if(MessageBox.Show(this,FormatCard(plan)+"\n\n开始新一轮？本轮进度从0开始，之前执行记录保留。","再次执行",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                t=store.CreateNextRun(definition.Id,plan);
            }
            else await adapter.Validate(t.Plan,operation.Token);
            if(t.Pending is not null&&MessageBox.Show(this,"上次批次未完全确认。继续会复核原批次，已不存在记录计入跳过，不重复认定删除成功。确认继续？","恢复核对",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            await executor.Start(t.Id,s=>Dispatcher.BeginInvoke(new Action(()=>status.Text=s)));RefreshTasks(t.Id);
        }
        catch(ConnectionIssue issue){OpenConnection(issue.ProfileId);throw;}
    }
    private void BuildConfiguration()
    {
        var configTabs=new TabControl{Margin=new Thickness(12)};tabs.Items.Add(new TabItem{Header="配置",Content=configTabs});var dbPanel=new StackPanel{Margin=new Thickness(14),MaxWidth=750,HorizontalAlignment=HorizontalAlignment.Left};configTabs.Items.Add(new TabItem{Header="数据库连接",Content=new ScrollViewer{Content=dbPanel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});
        dbProfiles=new ComboBox();dbPanel.Children.Add(dbProfiles);dbProfiles.SelectionChanged+=(_,_)=>{if(dbProfiles.SelectedItem is DbProfile p){editingDbId=p.Id;dbName.Text=p.Name;dbKind.SelectedItem=p.Kind;dbHost.Text=p.Host;dbPort.Text=p.Port.ToString();dbDatabase.Text=p.Database;dbUser.Text=p.User;integrated.IsChecked=p.WindowsAuthentication;trust.IsChecked=p.TrustCertificate;dbPassword.Clear();}};
        TextBox Field(Panel parent,string label,string value=""){parent.Children.Add(Label(label));var box=new TextBox{Text=value,MinWidth=600};parent.Children.Add(box);return box;}
        dbName=Field(dbPanel,"连接名称","本地数据库");dbPanel.Children.Add(Label("类型"));dbKind=new ComboBox{ItemsSource=Enum.GetValues<EngineKind>(),SelectedItem=EngineKind.SqlServer};dbPanel.Children.Add(dbKind);dbHost=Field(dbPanel,"主机 / SQL Server实例","(localdb)\\MSSQLLocalDB");dbPort=Field(dbPanel,"端口","1433");dbDatabase=Field(dbPanel,"数据库名称");dbUser=Field(dbPanel,"账号");dbPanel.Children.Add(Label("密码（留空保留）"));dbPassword=new PasswordBox{Padding=new Thickness(8)};dbPanel.Children.Add(dbPassword);integrated=new CheckBox{Content="SQL Server Windows集成认证",IsChecked=true};trust=new CheckBox{Content="信任SQL Server证书（仅可信环境）",IsChecked=true};dbPanel.Children.Add(integrated);dbPanel.Children.Add(trust);
        var actions=new WrapPanel();dbPanel.Children.Add(actions);Button(actions,"新建连接",()=>{editingDbId=null;dbProfiles.SelectedItem=null;dbName.Text="新连接";dbDatabase.Clear();dbUser.Clear();dbPassword.Clear();return Task.CompletedTask;});Button(actions,"保存连接",()=>{if(executor.IsRunning)throw new InvalidOperationException("执行期间请先暂停任务再修改连接。");if(!int.TryParse(dbPort.Text,out var port)||port is <1 or >65535)throw new InvalidOperationException("端口无效。");if(string.IsNullOrWhiteSpace(dbDatabase.Text)||string.IsNullOrWhiteSpace(dbHost.Text))throw new InvalidOperationException("请填写主机和数据库。");var p=new DbProfile{Id=editingDbId??Guid.NewGuid().ToString("N"),Name=dbName.Text.Trim(),Kind=(EngineKind)dbKind.SelectedItem,Host=dbHost.Text.Trim(),Port=port,Database=dbDatabase.Text.Trim(),User=dbUser.Text.Trim(),WindowsAuthentication=integrated.IsChecked==true,TrustCertificate=trust.IsChecked==true};if(dbPassword.Password.Length>0)store.SetSecret(p.Id,dbPassword.Password);store.SaveProfile(p);editingDbId=p.Id;dbPassword.Clear();LoadProfiles();RefreshBusinessConnections();return Task.CompletedTask;});Button(actions,"测试已保存连接",async()=>{if(dbProfiles.SelectedItem is not DbProfile p)throw new InvalidOperationException("请先保存并选择连接。");operation?.Dispose();operation=new();var id=await adapter.Identity(p,operation.Token);MessageBox.Show(this,"连接成功："+id);});
        var businessConfigPanel=new StackPanel{Margin=new Thickness(18),MaxWidth=920,HorizontalAlignment=HorizontalAlignment.Left};
        configTabs.Items.Add(new TabItem{Header="发现与业务目录",Content=new ScrollViewer{Content=businessConfigPanel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});
        BuildBusinessConfiguration(businessConfigPanel);
        var aiPanel=new StackPanel{Margin=new Thickness(14),MaxWidth=850,HorizontalAlignment=HorizontalAlignment.Left};configTabs.Items.Add(new TabItem{Header="大模型连接",Content=new ScrollViewer{Content=aiPanel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto}});
        aiName=Field(aiPanel,"原有模型的显示名称","默认模型");aiUrl=Field(aiPanel,"OpenAI兼容 Base URL（可填写DeepSeek、Qwen、GLM地址）");aiModel=Field(aiPanel,"模型ID（以服务商控制台为准）");aiPanel.Children.Add(Label("默认模型 API Key（留空保留）"));aiKey=new PasswordBox{Padding=new Thickness(8)};aiPanel.Children.Add(aiKey);aiTimeout=Field(aiPanel,"每个请求超时秒 10–600","120");aiMetadata=new CheckBox{Content="允许向所选模型发送表结构和讨论内容（业务字段值另行授权）",Margin=new Thickness(0,8,0,8)};aiPanel.Children.Add(aiMetadata);
        var aiActions=new WrapPanel();aiPanel.Children.Add(aiActions);Button(aiActions,"保存AI配置",()=>{if(!int.TryParse(aiTimeout.Text,out var timeout)||timeout is <10 or >600)throw new InvalidOperationException("超时需为10–600秒。");_ = Agent.Endpoint(aiUrl.Text);if(string.IsNullOrWhiteSpace(aiModel.Text))throw new InvalidOperationException("请填写模型ID。");if(string.IsNullOrWhiteSpace(aiName.Text))throw new InvalidOperationException("请给原有模型起名称。");if(backups.Any(x=>string.Equals(x.Name.Trim(),aiName.Text.Trim(),StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("模型名称不能重复。");var p=new AiProfile{Name=aiName.Text.Trim(),BaseUrl=aiUrl.Text.Trim(),Model=aiModel.Text.Trim(),TimeoutSeconds=timeout,AllowMetadata=aiMetadata.IsChecked==true,Backups=backups.ToList()};if(aiKey.Password.Length>0)store.SetSecret("ai-main",aiKey.Password);store.Save("ai","main",p);aiKey.Clear();RefreshModels();return Task.CompletedTask;});Button(aiActions,"测试已保存模型",async()=>{operation?.Dispose();operation=new();await agent.Test(store.Settings<AiProfile>("ai").FirstOrDefault()??throw new InvalidOperationException("请先保存AI配置。"),operation.Token);MessageBox.Show(this,"模型调用成功（仅测试OK提示，未执行数据库工具）。");});
        aiPanel.Children.Add(Label("其他可选模型（在数据库助手、业务查询页分别选择；不会自动切换）"));backupGrid=new DataGrid{Height=160};TextColumn(backupGrid,"名称","Name",130);TextColumn(backupGrid,"地址","BaseUrl",350);TextColumn(backupGrid,"模型","Model",180);aiPanel.Children.Add(backupGrid);var backupActions=new WrapPanel();aiPanel.Children.Add(backupActions);Button(backupActions,"添加模型",()=>{var panel=new StackPanel{Margin=new Thickness(16)};var name=Field(panel,"名称","可选模型");var url=Field(panel,"Base URL","https://api.deepseek.com");var model=Field(panel,"模型ID");panel.Children.Add(Label("API Key"));var key=new PasswordBox{Padding=new Thickness(8)};panel.Children.Add(key);var window=new Window{Owner=this,Title="添加模型",Content=panel,Width=700,Height=530,WindowStartupLocation=WindowStartupLocation.CenterOwner};var add=new Button{Content="添加（随后保存AI配置）"};panel.Children.Add(add);add.Click+=(_,_)=>{try{_ = Agent.Endpoint(url.Text);if(string.IsNullOrWhiteSpace(name.Text)||string.IsNullOrWhiteSpace(model.Text)||key.Password.Length==0)throw new InvalidOperationException("请填写模型名称、模型ID和Key。");if(string.Equals(name.Text.Trim(),aiName.Text.Trim(),StringComparison.OrdinalIgnoreCase)||backups.Any(x=>string.Equals(x.Name.Trim(),name.Text.Trim(),StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("模型名称不能重复。");var id=Guid.NewGuid().ToString("N");store.SetSecret(id,key.Password);backups.Add(new(name.Text,url.Text.Trim(),model.Text.Trim(),id));backupGrid.ItemsSource=backups.ToList();window.Close();}catch(Exception ex){MessageBox.Show(window,Safe(ex));}};window.ShowDialog();return Task.CompletedTask;});Button(backupActions,"移除所选模型",()=>{if(backupGrid.SelectedItem is AiConnection p)backups.Remove(p);backupGrid.ItemsSource=backups.ToList();RefreshModels();return Task.CompletedTask;});
        aiPanel.Children.Add(Label("凭据使用当前Windows用户DPAPI加密。本机模型可使用HTTP，云端使用HTTPS。配置不会出现在讨论和审计中。"));
    }
    private void LoadProfiles(){var profiles=store.Settings<DbProfile>("database");var sourceId=(source.SelectedItem as DbProfile)?.Id;var archiveId=(archive.SelectedItem as DbProfile)?.Id;source.ItemsSource=profiles;source.SelectedItem=profiles.FirstOrDefault(p=>p.Id==sourceId)??profiles.FirstOrDefault();archive.ItemsSource=profiles;archive.SelectedItem=profiles.FirstOrDefault(p=>p.Id==archiveId)??source.SelectedItem;dbProfiles.ItemsSource=profiles;dbProfiles.SelectedItem=profiles.FirstOrDefault(p=>p.Id==editingDbId);}
    private void LoadAi(){var p=store.Settings<AiProfile>("ai").FirstOrDefault()??new();aiName.Text=p.Name;aiUrl.Text=p.BaseUrl;aiModel.Text=p.Model;aiTimeout.Text=p.TimeoutSeconds.ToString();aiMetadata.IsChecked=p.AllowMetadata;backups=p.Backups.ToList();backupGrid.ItemsSource=backups.ToList();RefreshModels();}
    private void RefreshModels()
    {
        var settings=store.Settings<AiProfile>("ai").FirstOrDefault()??new();var list=Agent.Models(settings);
        var assistantId=(assistantModel.SelectedItem as AiConnection)?.SecretId;var businessId=(businessModel.SelectedItem as AiConnection)?.SecretId;
        assistantModel.ItemsSource=list;assistantModel.SelectedItem=list.FirstOrDefault(x=>x.SecretId==assistantId)??list[0];
        businessModel.ItemsSource=list;businessModel.SelectedItem=list.FirstOrDefault(x=>x.SecretId==businessId)??list[0];
    }
    private async void OnClosing(object? sender,System.ComponentModel.CancelEventArgs e)
    {
        if(allowClose)return;e.Cancel=true;if(closing)return;closing=true;operation?.Cancel();tabs.IsEnabled=false;status.Text="正在停止任务并保存断点，等待当前数据库操作取消或回滚……";
        try{runQueue.Clear();await executor.Stop();while(busy)await Task.Delay(100);allowClose=true;Close();}catch(Exception ex){closing=false;tabs.IsEnabled=true;status.Text="尚未安全退出："+Safe(ex);}
    }
}

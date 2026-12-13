using System.Windows;
using System.Windows.Controls;
using System.Data;
using Cleanup.Core;

namespace Cleanup.Desktop;

public sealed partial class MainWindow
{
    private readonly ComboBox businessConnections=new(),businessTables=new(),businessEntries=new();
    private readonly TextBox businessSubnet=new(){Width=130,Text="192.168.1"};private readonly ListBox businessDiscoveries=new(){Height=75};
    private readonly ComboBox businessModel=new(){Width=210,DisplayMemberPath="Name"};
    private readonly ComboBox businessDatabase=new(){Width=300,HorizontalAlignment=HorizontalAlignment.Left};
    private readonly TextBox businessName=new(),businessDescription=new(),businessQuestion=new(){Height=72,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap};
    private readonly TextBox businessAnswer=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly DataGrid businessResults=new(){AutoGenerateColumns=true,CanUserAddRows=false,IsReadOnly=true,RowHeight=32};
    private readonly TextBox businessFollowUp=new(){Height=55,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap};
    private readonly TextBox businessDialogue=new(){Height=90,IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly CheckBox shareBusinessSample=new(){Content="允许把本轮结果摘要和前50行样本作为业务材料发给所选模型（不发送全部10,000行）"};
    private BusinessResult? lastBusinessResult;private readonly List<ChatMessage> businessHistory=[];
    private BusinessQuery BusinessService=>new(store,adapter,agent);
    private void BuildBusinessQuery()
    {
        var root=new Grid{Margin=new Thickness(16)};root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        tabs.Items.Add(new TabItem{Header="业务查询",Content=root});
        var intro=Label("先在配置页保存数据库连接和业务表。选择数据库，再说明要查的业务；AI 只在所选数据库中匹配表。每次最多返回10,000行，结果可继续追问。");root.Children.Add(intro);
        var database=new StackPanel();database.Children.Add(Label("选择已配置的数据库"));database.Children.Add(businessDatabase);Grid.SetRow(database,1);root.Children.Add(database);
        var prompt=new StackPanel();prompt.Children.Add(Label("业务问题"));prompt.Children.Add(businessQuestion);Grid.SetRow(prompt,2);root.Children.Add(prompt);
        var actions=new WrapPanel();Grid.SetRow(actions,3);root.Children.Add(actions);
        actions.Children.Add(Label("使用模型"));actions.Children.Add(businessModel);
        Button(actions,"提问查询",async()=>{var q=businessQuestion.Text.Trim();if(q.Length==0||businessDatabase.SelectedItem is not DbProfile profile)throw new InvalidOperationException("请选择数据库并输入业务问题。");operation?.Dispose();operation=new();businessResults.ItemsSource=null;lastBusinessResult=null;businessHistory.Clear();businessDialogue.Clear();var result=await BusinessService.Ask(profile.Id,q,operation.Token,(businessModel.SelectedItem as AiConnection)?.SecretId);lastBusinessResult=result;businessAnswer.Text=$"来源：{result.Source}  ·  返回 {result.Rows.Count:N0} 行（上限10,000）\n口径：{result.Note}\nSQL：{result.Sql}";var data=new DataTable();foreach(var field in result.Columns)data.Columns.Add(field);foreach(var values in result.Rows)data.Rows.Add(values.Cast<object>().ToArray());businessResults.ItemsSource=data.DefaultView;});
        var cancel=new Button{Content="取消查询"};cancel.Click+=(_,_)=>operation?.Cancel();actions.Children.Add(cancel);
        var output=new Grid();output.RowDefinitions.Add(new(){Height=new GridLength(110)});output.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});output.RowDefinitions.Add(new(){Height=GridLength.Auto});output.Children.Add(businessAnswer);Grid.SetRow(businessResults,1);output.Children.Add(businessResults);
        var discussion=new StackPanel{Margin=new Thickness(0,8,0,0)};discussion.Children.Add(Label("继续分析本轮结果"));discussion.Children.Add(shareBusinessSample);discussion.Children.Add(businessFollowUp);
        var followActions=new WrapPanel();discussion.Children.Add(followActions);Button(followActions,"查看发送内容",()=>{if(lastBusinessResult is null)throw new InvalidOperationException("请先完成一次业务查询。");ShowText("本轮业务材料预览",BusinessQuery.ResultContext(lastBusinessResult,shareBusinessSample.IsChecked==true));return Task.CompletedTask;});Button(followActions,"发送追问",async()=>{if(lastBusinessResult is null)throw new InvalidOperationException("请先完成一次业务查询。");var q=businessFollowUp.Text.Trim();if(q.Length==0)throw new InvalidOperationException("请输入追问内容。");operation?.Dispose();operation=new();var context=BusinessQuery.ResultContext(lastBusinessResult,shareBusinessSample.IsChecked==true);var answer=await agent.BusinessFollowUp(context,businessHistory.TakeLast(8).ToList(),q,operation.Token,(businessModel.SelectedItem as AiConnection)?.SecretId);businessHistory.Add(new("user",q));businessHistory.Add(new("assistant",answer));businessDialogue.Text=string.Join("\n\n",businessHistory.TakeLast(8).Select(x=>(x.Role=="user"?"你：":"AI：")+x.Text));businessFollowUp.Clear();});
        discussion.Children.Add(businessDialogue);var followPanel=new Expander{Header="基于本轮结果继续对话",Content=discussion,IsExpanded=false,Margin=new Thickness(0,8,0,0)};Grid.SetRow(followPanel,2);output.Children.Add(followPanel);Grid.SetRow(output,4);root.Children.Add(output);
    }
    private void BuildBusinessConfiguration(Panel dbPanel)
    {
        StackPanel Card(string number,string title,string help)
        {
            var body=new StackPanel{Margin=new Thickness(22,18,22,18)};
            body.Children.Add(new TextBlock{Text=number+"  "+title,FontSize=19,FontWeight=FontWeights.SemiBold,Foreground=System.Windows.Media.Brushes.DarkSlateBlue});
            var note=Label(help);note.Margin=new Thickness(0,8,0,16);body.Children.Add(note);
            dbPanel.Children.Add(new Border{Child=body,Background=System.Windows.Media.Brushes.White,BorderBrush=new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220,229,240)),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),Margin=new Thickness(0,0,0,18),MinWidth=780});
            return body;
        }
        var discovery=Card("01","发现数据库服务","填写网段前三段，扫描 SQL Server 1433 和 MySQL 3306。开放端口只是线索，仍需填写数据库名和凭据后测试连接。");
        discovery.Children.Add(Label("网段前三段，例如 192.168.1"));businessSubnet.Width=250;businessSubnet.Height=36;businessSubnet.HorizontalAlignment=HorizontalAlignment.Left;
        var scanActions=new StackPanel{Orientation=Orientation.Horizontal};scanActions.Children.Add(businessSubnet);Button(scanActions,"扫描网段",async()=>{operation?.Dispose();operation=new();businessDiscoveries.ItemsSource=await DatabaseDiscovery.Scan24(businessSubnet.Text,operation.Token);});discovery.Children.Add(scanActions);
        discovery.Children.Add(Label("发现的候选服务"));businessDiscoveries.Width=650;businessDiscoveries.Height=115;businessDiscoveries.HorizontalAlignment=HorizontalAlignment.Left;discovery.Children.Add(businessDiscoveries);
        Button(discovery,"选中后填写连接配置",()=>{if(businessDiscoveries.SelectedItem is not DiscoveredDatabase d)throw new InvalidOperationException("请先选择候选服务。");editingDbId=null;dbProfiles.SelectedItem=null;dbName.Text=d.Host+" 数据库";dbHost.Text=d.Host;dbPort.Text=d.Port.ToString();dbKind.SelectedItem=d.Kind;dbDatabase.Clear();dbUser.Clear();dbPassword.Clear();integrated.IsChecked=false;if(tabs.Items[3] is TabItem config&&config.Content is TabControl sections)sections.SelectedIndex=0;return Task.CompletedTask;});
        var catalog=Card("02","选择可查询的业务表","先在“数据库连接”保存并测试连接。选择一个连接，读取它的表，然后告诉 AI 这张表在业务上代表什么。");
        catalog.Children.Add(Label("已保存的数据库连接"));businessConnections.Width=480;businessConnections.HorizontalAlignment=HorizontalAlignment.Left;catalog.Children.Add(businessConnections);
        catalog.Children.Add(Label("数据库表"));businessTables.Width=480;businessTables.HorizontalAlignment=HorizontalAlignment.Left;catalog.Children.Add(businessTables);
        Button(catalog,"读取这个数据库的表",async()=>{if(businessConnections.SelectedItem is not DbProfile p)throw new InvalidOperationException("请选择已保存的连接。");operation?.Dispose();operation=new();businessTables.ItemsSource=await adapter.Tables(p,operation.Token);});
        catalog.Children.Add(Label("业务表名称，例如：当前生产记录"));businessName.Width=600;businessName.HorizontalAlignment=HorizontalAlignment.Left;catalog.Children.Add(businessName);
        catalog.Children.Add(Label("用途、关键字段和统计口径（描述越明确，匹配越可靠）"));businessDescription.Width=700;businessDescription.Height=92;businessDescription.AcceptsReturn=true;businessDescription.TextWrapping=TextWrapping.Wrap;businessDescription.HorizontalAlignment=HorizontalAlignment.Left;catalog.Children.Add(businessDescription);
        Button(catalog,"加入业务目录",()=>{if(businessConnections.SelectedItem is not DbProfile p||businessTables.SelectedItem is not string value)throw new InvalidOperationException("请选择连接和表。");var dot=value.IndexOf('.');if(dot<1)throw new InvalidOperationException("表名无效。");BusinessService.Save(new(Guid.NewGuid().ToString("N"),p.Id,value[..dot],value[(dot+1)..],businessName.Text.Trim(),businessDescription.Text.Trim()));RefreshBusinessEntries();return Task.CompletedTask;});
        var saved=Card("03","管理已开放的表","只有目录中的表会参加业务查询。移出目录只会撤销查询入口，不会删除数据库里的表。");
        businessEntries.Width=600;businessEntries.HorizontalAlignment=HorizontalAlignment.Left;saved.Children.Add(businessEntries);
        Button(saved,"移出所选业务表",()=>{if(businessEntries.SelectedItem is not BusinessTable t)throw new InvalidOperationException("请选择目录中的表。");if(MessageBox.Show(this,"从业务目录移除“"+t.Name+"”？不会删除数据库表。","移出目录",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return Task.CompletedTask;store.DeleteSetting("business-table",t.Id);RefreshBusinessEntries();return Task.CompletedTask;});
        RefreshBusinessConnections();RefreshBusinessEntries();
    }
    private void RefreshBusinessConnections(){var selected=(businessConnections.SelectedItem as DbProfile)?.Id;var queryId=(businessDatabase.SelectedItem as DbProfile)?.Id;var list=store.Settings<DbProfile>("database");businessConnections.ItemsSource=list;businessConnections.SelectedItem=list.FirstOrDefault(p=>p.Id==selected)??list.FirstOrDefault();businessDatabase.ItemsSource=list;businessDatabase.SelectedItem=list.FirstOrDefault(p=>p.Id==queryId)??list.FirstOrDefault();}
    private void RefreshBusinessEntries(){businessEntries.ItemsSource=BusinessService.Catalog();businessEntries.DisplayMemberPath="Name";}
}

// SPDX-License-Identifier: MPL-2.0
using System.Windows.Controls;
namespace FlintBox;
public partial class MainWindow
{
    partial void AddAdvancedTools(WrapPanel tools){
        tools.Children.Add(ToolButton("Firewall, NAT и WAN",()=>OpenAdvancedNetwork(this,new())));
        tools.Children.Add(ToolButton("Родительский контроль",()=>OpenFamily(this,null)));
        tools.Children.Add(ToolButton("AdGuard Home",()=>OpenFamily(this,null,openAdGuard:true)));
        tools.Children.Add(ToolButton("LED и перезагрузка",OpenSystemTimers));
        tools.Children.Add(ToolButton("Время и доступ",OpenLocalSystem));
        AddAdminTools(tools);
    }
    partial void AddAdminTools(WrapPanel tools);
}

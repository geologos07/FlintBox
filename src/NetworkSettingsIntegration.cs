// SPDX-License-Identifier: MPL-2.0
using System.Windows.Controls;
namespace FlintBox;
public partial class MainWindow
{
    partial void AddExtraTools(WrapPanel tools){
        tools.Children.Add(ToolButton("LAN, DHCP, DNS и Wi-Fi",()=>OpenNetworkSettings(this,new())));
        tools.Children.Add(ToolButton("QR Wi-Fi",()=>new WifiQr(data?.Ssid??""){Owner=this}.ShowDialog()));
        AddAdvancedTools(tools);
    }
    partial void AddAdvancedTools(WrapPanel tools);
}

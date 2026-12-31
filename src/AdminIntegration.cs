// SPDX-License-Identifier: MPL-2.0
using System.Windows.Controls;
namespace FlintBox;
public partial class MainWindow
{
    partial void AddAdminTools(WrapPanel tools){
        tools.Children.Add(ToolButton("Администрирование",()=>OpenAdmin(this,new())));
    }
}

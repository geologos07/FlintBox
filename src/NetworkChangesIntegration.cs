// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Controls;
namespace FlintBox;
public partial class MainWindow
{
    partial void AddClientActions(StackPanel panel,Window dialog,Client client)
    {
        panel.Children.Add(ToolButton("Управление устройством",()=>{
            var fresh=CurrentClient(client.Mac);
            if(fresh==null||failed){MessageBox.Show(dialog,"Обновите список устройств.");return;}
            dialog.Close();OpenClientNetwork(fresh);
        }));
        panel.Children.Add(ToolButton("Родительский контроль и расписание",()=>{
            if(session==null || paused || failed || merged.Count(x=>x.Mac==client.Mac)!=1 ||
                FamilyProfilesView.CanonicalMac(client.Mac)==null)
            {
                MessageBox.Show(dialog,"Обновите список и выберите устройство с однозначным MAC-адресом.");
                return;
            }
            OpenFamily(dialog,client.Mac);
        }));
    }
}

// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

internal sealed partial class TelemetryJournal
{
    private const int MiB=1024*1024;
    private static readonly int[] Days=[1,7,14,30];
    private static readonly int[] Budgets=[8,16,32,64,128,256];

    private static (int Days,int Capacity) ParseLimits(byte[] bytes)
    {
        if(bytes.Length!=3 || bytes[0]!=1 || bytes[1]>=Days.Length || bytes[2]>=Budgets.Length)
            throw new InvalidDataException("Проверьте настройки истории для этого профиля.");
        return (Days[bytes[1]],Budgets[bytes[2]]);
    }

    private (int Days,int Capacity) LoadLimits()
    {
        string path=Path.Combine(directory,"limits.bin");
        RejectReparseDirectories(directory);
        RejectReparseFile(path);
        if(!File.Exists(path))return (MaximumRetentionDays,(int)(DefaultMaxBytes/MiB));
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length!=3)throw new InvalidDataException();
        byte[] raw=new byte[3];stream.ReadExactly(raw);
        return ParseLimits(raw);
    }

    private void SaveLimits(byte[] bytes)
    {
        _=ParseLimits(bytes);
        using var store=OpenStore(CancellationToken.None);
        string file=Path.Combine(directory,"limits.bin");
        RejectReparseFile(file);
        string temp=Path.Combine(directory,"pending");
        using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            stream.Write(bytes);stream.Flush(true);
        }
        File.Move(temp,file,true);
    }

    internal void EditLimits(Window owner)
    {
        var win=new Window{Owner=owner,Title="Хранение истории",Width=470,ResizeMode=ResizeMode.NoResize,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,SizeToContent=SizeToContent.Height};
        var panel=new StackPanel{Margin=new Thickness(18)};
        win.Content=panel;
        void Note(string text)=>panel.Children.Add(new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,6)});
        Note("Локальная история текущего подключения. Срок в днях");
        var days=new ComboBox{ItemsSource=Days};
        panel.Children.Add(days);
        Note("Лимит данных в МиБ");
        var capacity=new ComboBox{ItemsSource=Budgets};
        panel.Children.Add(capacity);
        try{
            var value=LoadLimits();
            days.SelectedItem=value.Days;
            capacity.SelectedItem=value.Capacity;
        }catch{days.SelectedItem=MaximumRetentionDays;capacity.SelectedItem=(int)(DefaultMaxBytes/MiB);}
        Note("После повторного подключения старые измерения сверх лимита будут удалены без возможности восстановления. Настройки роутера останутся прежними.");
        var error=new TextBlock{TextWrapping=TextWrapping.Wrap};
        panel.Children.Add(error);
        var button=new Button{Content="Сохранить для следующего подключения",Margin=new Thickness(0,10,0,0)};
        panel.Children.Add(button);
        button.Click+=async (_,_)=>{
            button.IsEnabled=false;
            try{
                byte[] raw=[1,checked((byte)days.SelectedIndex),checked((byte)capacity.SelectedIndex)];
                await Task.Run(()=>SaveLimits(raw));
                if(win.IsVisible)win.Close();
            }catch{error.Text="Настройки не сохранены. Проверьте доступ к локальному хранилищу.";button.IsEnabled=true;}
        };
        win.ShowDialog();
    }

    internal static void CheckLimits()
    {
        if(ParseLimits([1,0,0])!=(1,8)||ParseLimits([1,3,5])!=(30,256))throw new InvalidDataException();
        foreach(var bytes in new byte[][]{[],[0,0,0],[1,4,0],[1,0,6],[1,0,0,0]})
        {
            try{ParseLimits(bytes);}catch(InvalidDataException){continue;}
            throw new InvalidDataException("Неверный лимит истории принят.");
        }
    }
}

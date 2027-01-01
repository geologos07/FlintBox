// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;

namespace FlintBox;

public partial class MainWindow
{
    internal string? PanelSessionSecret { private get; set; }
    ClientPanelSnapshot? panelSnapshot;
    CancellationTokenSource? panelRequest;
    string panelNotice="";
    bool panelChanging;
    bool PanelReady => page==2 && !paused && !failed && session!=null && !lifetime.IsCancellationRequested &&
        data?.Capabilities.SupportedPlatform==true;
    bool PanelWrite => PanelReady && CanEditNetwork() && data?.Capabilities.ConfigReadable==true &&
        LocalObservation.BlockReason()==null;

    void InitDashboard()
    {
        Closed+=(_,_)=>PanelSessionSecret=null;
        Dashboard.ShowClient+=row=>ClientDetails(row.Device);
        Dashboard.EditReservation+=OpenDashboardReservation;
        Dashboard.Requested+=ChangeDashboard;
    }

    Client? CurrentClient(string mac) => page==2
        ? Dashboard.Clients.SingleOrDefault(r=>r.Mac==mac)?.Device : merged.SingleOrDefault(c=>c.Mac==mac);

    void DrawDashboard()
    {
        if(page!=2)return;
        string message=paused ? "Опрос приостановлен. Данные GL.iNet скрыты." :
            failed ? "Нет связи с Flint. Показаны доступные источники." :
            panelChanging ? "Ожидаем подтверждения от Flint…" :
            !PanelReady ? "Доступен основной мониторинг. Статистика GL.iNet требует доступа к Flint 2 с прошивкой 4.11.5." :
            panelSnapshot==null && panelNotice=="" ? "Запрашиваем статистику GL.iNet…" : panelNotice;
        Dashboard.Present(merged,panelSnapshot,!panelChanging && PanelWrite,message);
    }

    void ClearDashboard()
    {
        panelRequest?.Cancel();
        panelRequest=null;
        panelSnapshot=null;
        panelNotice="";
        Dashboard.Preferences.IsOpen=false;
        DrawDashboard();
    }

    async void PollDashboard()
    {
        if(page!=2 || !IsLoaded || panelChanging)return;
        if(!PanelReady){ ClearDashboard(); return; }
        if(panelRequest!=null)return;
        if(profile.PasswordMode && profile.Secret==null && PanelSessionSecret==null)
        {
            panelNotice="Для автоматического чтения статистики GL.iNet нужен сохранённый пароль SSH или вход по ключу.";
            DrawDashboard();
            return;
        }
        using var request=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(12));
        var active=session;
        panelRequest=request;
        ClientPanelSnapshot? result=null;
        try
        {
            var connection=profile with {Secret=profile.Secret??PanelSessionSecret};
            result=await Router.ReadClientPanel(profile,connection.PasswordMode ? connection.ReadPassword() : null,request.Token);
        }
        catch(Exception) { /* SSH output can contain private device data. */ }
        if(panelRequest!=request)return;
        panelRequest=null;
        if(!PanelReady || active!=session)return;
        panelSnapshot=result;
        panelTime=result==null?null:DateTimeOffset.UtcNow;
        panelNotice=result==null ? "Статистика GL.iNet недоступна. Основной опрос продолжен." : "";
        DrawDashboard();
    }

    void OpenDashboardReservation(ClientDashboardRow row)
    {
        if(!PanelWrite || panelChanging || !row.CanReserve)return;
        var dialog=CreateNetworkDialog("Резервирование IP · "+row.Name);
        dialog.Explain($"{row.Name} · {row.Mac}");
        dialog.Loaded+=async (_,_)=>{
            try { await LoadReservation(dialog,row.Device,dialog.Token); }
            catch(Exception e) when(e is InvalidDataException or InvalidOperationException){dialog.ShowMessage(e.Message);}
            catch { dialog.ShowMessage("Не удалось прочитать резервирование. Проверьте соединение."); }
        };
        dialog.ShowDialog();
        ClearDashboard();
        PollDashboard();
    }

    async void ChangeDashboard(ClientPanelAction action,ClientDashboardRow? row)
    {
        if(panelChanging || !PanelWrite || panelSnapshot==null)return;
        bool? expected=action switch {
            ClientPanelAction.Reset=>false,
            ClientPanelAction.AutoRemove=>panelSnapshot.AutoRemove,
            ClientPanelAction.Block when row?.CanBlock==true=>row.Blocked,
            _=>null
        };
        if(!expected.HasValue)return;
        string confirm=action switch {
            ClientPanelAction.Reset=>"Сбросить накопленную статистику трафика всех клиентов на Flint? Восстановить эти счётчики нельзя.",
            ClientPanelAction.AutoRemove when expected.Value=>"Выключить автоматическое удаление отключенных клиентов на Flint? Отключённые устройства останутся в списке.",
            ClientPanelAction.AutoRemove=>"Включить автоматическое удаление отключенных клиентов на Flint? Записи отключённых устройств и связанные ограничения скорости могут быть удалены. Вернуть их автоматически нельзя.",
            _=>$"{(expected.Value?"Убрать из чёрного списка":"Заблокировать")} {row!.Name} ({row.Mac}) на Flint? Доступ устройства к сети изменится."
        };
        panelChanging=true;
        panelRequest?.Cancel();
        panelRequest=null;
        DrawDashboard();
        try
        {
            if(MessageBox.Show(this,confirm,"Клиенты · GL.iNet",MessageBoxButton.YesNo,MessageBoxImage.Warning,
                MessageBoxResult.No)!=MessageBoxResult.Yes || !PanelWrite || !GetOperationPassword(out var password))return;
            if(!PanelWrite)return;
            await Router.ApplyClientPanel(profile,password,action,row?.Mac,expected.Value,lifetime.Token);
        }
        catch(Exception e)
        {
            if(!lifetime.IsCancellationRequested)
                MessageBox.Show(this,e is InvalidDataException ? e.Message : "Нет подтверждения от Flint. Проверьте состояние перед повтором.","Клиенты");
        }
        finally
        {
            panelChanging=false;
            ClearDashboard();
            PollDashboard();
        }
    }
}

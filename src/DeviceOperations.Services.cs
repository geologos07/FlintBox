// SPDX-License-Identifier: MPL-2.0
using System.Windows;

namespace FlintBox;

internal sealed partial class DeviceOperations
{
    internal Task<ServiceTelemetry> ReadServices(string? password, CancellationToken token)
    {
        if (Features.Route(DeviceOperation.Vendor) != DeviceAccess.VendorUbus)
            throw new InvalidOperationException("Нет подтверждённых методов чтения.");
        return Router.QueryServices(Connection, password, token);
    }
}

public sealed partial class Router
{
    internal static async Task<ServiceTelemetry> QueryServices(Profile profile, string? password, CancellationToken token)
    {
        var raw = await RunNetworkScript(profile, password, MaintenanceScript("device-services.sh"), token);
        return ServiceTelemetry.Parse(raw);
    }
}

public partial class MainWindow
{
    private async void ReadServiceStatus(object sender, RoutedEventArgs e)
    {
        if (failed || session == null || deviceOperation)
        {
            ServiceResultText.Text="Дождитесь подключения и завершения текущей операции.";
            return;
        }
        var active=session;
        ServiceRead.IsEnabled=false;
        try
        {
            if (!GetOperationPassword(out var password)) return;
            ServiceResultText.Text="Читаем состояние служб…";
            var result=await Operations.ReadServices(password,lifetime.Token);
            if (failed || session!=active || lifetime.IsCancellationRequested)
            {
                ServiceResultText.Text="Сеанс изменился. Обновите показания.";
                return;
            }
            static string Flag(bool? value) => value switch { true=>"да", false=>"нет", _=>"—" };
            ServiceResultText.Text=$"Снимок {DateTime.Now:HH:mm:ss}   ·   Mesh инициализирован — {Flag(result.MeshInitialized)}   ·   DPI активен — {Flag(result.Dpi)}\n"+
                $"Счётчики GL.iNet   ·   Wi-Fi {result.Wireless?.ToString() ?? "—"}   ·   кабель {result.Cable?.ToString() ?? "—"}";
        }
        catch (OperationCanceledException) { ServiceResultText.Text="Чтение отменено или истекло время ожидания."; }
        catch { ServiceResultText.Text="Снимок недоступен. Проверьте подключение и доступные методы."; }
        finally { ServiceRead.IsEnabled=true; }
    }
}

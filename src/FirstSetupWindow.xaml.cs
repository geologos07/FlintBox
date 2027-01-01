// SPDX-License-Identifier: MPL-2.0
using System.Windows;

namespace FlintBox;

internal sealed partial class FirstSetupWindow : Window
{
    readonly CancellationTokenSource closed = new();
    readonly FirstSetupProtocol protocol = FirstSetupProtocol.Local;
    FirstSetupEndpoint? approvedEndpoint;
    FirstSetupDevice? approvedDevice;
    bool busy;

    internal FirstSetupWindow()
    {
        InitializeComponent();
        ZoneChoice.ItemsSource = LocalManagement.Zones.Keys.ToArray();
        ZoneChoice.SelectedIndex = -1;
        Address.TextChanged += (_, _) => InvalidateApproval();
        Https.Checked += (_, _) => InvalidateApproval();
        Https.Unchecked += (_, _) => InvalidateApproval();
        CertificatePin.TextChanged += (_, _) => InvalidateApproval();
        Trust.Checked += (_, _) => UpdateControls();
        Trust.Unchecked += (_, _) => InvalidateApproval();
        Closed += (_, _) =>
        {
            closed.Cancel();
            ClearPassword();
        };
        UpdateControls();
    }

    void ClearPassword()
    {
        Password.Clear();
        Confirmation.Clear();
    }

    void InvalidateApproval()
    {
        approvedEndpoint = null;
        approvedDevice = null;
        ClearPassword();
        Status.Text = "";
        UpdateControls();
    }

    void UpdateControls()
    {
        Wifi.IsEnabled = Address.IsEnabled = Https.IsEnabled = Trust.IsEnabled = CertificatePin.IsEnabled = !busy;
        Probe.IsEnabled = !busy && Trust.IsChecked == true;
        PasswordForm.Visibility = approvedDevice is { Initialized: false } device && !protocol.Attempted(device)
            ? Visibility.Visible : Visibility.Collapsed;
        PasswordForm.IsEnabled = !busy;
        TransportNotice.Visibility = Https.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        CertificateOptions.Visibility = Https.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    void OpenWifi(object sender, RoutedEventArgs e)
    {
        Trust.IsChecked = false;
        InvalidateApproval();
        new WifiQr("") { Owner = this }.ShowDialog();
        Status.Text = "После подключения ПК подтвердите локальное соединение и проверьте состояние роутера.";
    }

    async void CheckRouter(object sender, RoutedEventArgs e)
    {
        if (busy || Trust.IsChecked != true)
            return;
        InvalidateApproval();
        busy = true;
        UpdateControls();
        Status.Text = "Читаем состояние GL-MT6000…";
        try
        {
            var endpoint = FirstSetupProtocol.Endpoint(Address.Text, Https.IsChecked == true,
                Https.IsChecked == true ? CertificatePin.Text : "");
            var device = await protocol.InspectAsync(endpoint, closed.Token);
            if (closed.IsCancellationRequested)
                return;
            approvedEndpoint = endpoint;
            approvedDevice = device;
            Status.Text = device.Initialized
                ? $"GL-MT6000 · MAC {DisplayMac(device)}. Первичная настройка уже выполнена."
                : protocol.Attempted(device)
                    ? $"GL-MT6000 · MAC {DisplayMac(device)}. Настройка пока не подтверждена. Подождите и проверьте состояние снова. Если устройство всё ещё не настроено, перезапустите FlintBox перед новой ручной попыткой."
                    : $"GL-MT6000 · MAC {DisplayMac(device)}. Прошивка 4.11.5 подтверждена. Роутер ожидает первичной настройки.";
        }
        catch (Exception ex) { ShowError(ex); }
        finally { busy = false; UpdateControls(); }
    }

    async void ApplyPassword(object sender, RoutedEventArgs e)
    {
        if (busy || Trust.IsChecked != true || approvedEndpoint is not FirstSetupEndpoint endpoint ||
            approvedDevice is not { Initialized: false } device || protocol.Attempted(device))
            return;
        if (LocalObservation.BlockReason() is string block) { Status.Text = block; return; }
        if (!FirstSetupProtocol.ValidPassword(Password.Password))
        {
            Status.Text = "Пароль не соответствует требованиям прошивки. Проверьте длину и сочетание символов.";
            return;
        }
        if (Password.Password != Confirmation.Password)
        {
            Status.Text = "Пароли в двух полях различаются.";
            return;
        }
        if (LanguageChoice.SelectedValue is not string language || ZoneChoice.SelectedItem is not string zone)
        {
            Status.Text = "Выберите язык панели и часовой пояс.";
            return;
        }
        if (MessageBox.Show(this,
                $"Установить пароль администратора на GL-MT6000 по адресу {endpoint.Uri.Host}, MAC {DisplayMac(device)}? " +
                "Сверьте устройство перед отправкой.",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        busy = true;
        UpdateControls();
        Status.Text = "Повторно проверяем устройство перед установкой пароля…";
        try
        {
            var task = protocol.InitializeAsync(endpoint, device, Password.Password, language, zone, closed.Token);
            ClearPassword();
            var result = await task;
            if (!closed.IsCancellationRequested)
                Status.Text = result == FirstSetupResult.Initialized
                    ? "Роутер подтвердил первичную настройку. Для мониторинга вернитесь к профилям SSH."
                    : result == FirstSetupResult.Rejected
                    ? "Панель отклонила установку пароля. Проверьте состояние роутера заново перед новой попыткой."
                    : "Роутер пока не подтвердил первичную настройку. Восстановите локальное подключение и нажмите «Проверить состояние».";
        }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            approvedEndpoint = null;
            approvedDevice = null;
            ClearPassword();
            busy = false;
            UpdateControls();
        }
    }

    static string DisplayMac(FirstSetupDevice device) =>
        string.Join(":", Enumerable.Range(0, 6).Select(i => device.Mac.Substring(i * 2, 2)));

    void ShowError(Exception ex)
    {
        if (closed.IsCancellationRequested)
            return;
        Status.Text = ex switch
        {
            FirstSetupException error => error.Message,
            OperationCanceledException => "Роутер вовремя не ответил. Проверьте локальное подключение.",
            _ => "Не удалось проверить панель роутера. Проверьте адрес, локальное подключение и режим HTTP или HTTPS."
        };
    }
}

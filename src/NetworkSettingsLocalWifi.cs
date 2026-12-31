// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.IO;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private void AppendLocalWifi(NetworkSettingsDialog dialog)
    {
        dialog.Button("Точки доступа Wi-Fi и IoT", async token =>
        {
            var config = await dialog.Read("wireless", token);
            string[] devices = config.Sections("wifi-device").ToArray();
            if (devices.Length > 0 && devices.All(section => config.Get(section, "type") == "mac80211"))
                AppendIotAccessPoint(dialog, config);
            var interfaces = config.Sections("wifi-iface").Where(section => LocalNetworkSettings.EditableAccessPoint(config, section)).ToArray();
            if (interfaces.Length == 0) dialog.Explain("Поддерживаемые пользовательские точки доступа отсутствуют.");
            foreach (string section in interfaces)
            {
                string? device = config.Get(section, "device");
                string? band = device is null ? null : LocalNetworkSettings.RadioBand(config, device);
                string caption = $"{config.Get(section, "ssid") ?? section} · {band ?? "диапазон неизвестен"} · {config.Get(section, "network") ?? "сеть неизвестна"}";
                dialog.Button(caption, async applyToken =>
                {
                    var capability = await ProbeLocalRadio(config, device, applyToken);
                    OpenLocalAccessPoint(dialog, config, section, capability, device);
                });
            }
        });
        dialog.Button("Радиомодули Wi-Fi", async token =>
        {
            var config = await dialog.Read("wireless", token);
            var radios = config.Sections("wifi-device").Where(section => LocalNetworkSettings.RadioBand(config, section) is not null).ToArray();
            if (radios.Length == 0) throw new InvalidDataException("Поддерживаемые пользовательские радиомодули не найдены.");
            foreach (string radio in radios)
                dialog.Button($"{radio} · {LocalNetworkSettings.RadioBand(config, radio)}", async applyToken =>
                {
                    var capability = await ProbeLocalRadio(config, radio, applyToken);
                    OpenLocalRadio(dialog, config, radio, capability);
                });
        });
    }

    private async Task<LocalRadioCapabilities> ProbeLocalRadio(NetworkConfig config, string? radio, CancellationToken token)
    {
        if (radio is null || LocalNetworkSettings.RadioBand(config, radio) is not string band)
            return LocalRadioCapabilities.Parse("", "");
        bool mediaTek = config.Get(radio, "type") == "mtk";
        string? country = config.Get(radio, "country");
        if (!GetOperationPassword(out var password)) throw new OperationCanceledException();
        try { return await Operations.ReadLocalRadio(password, radio, band, mediaTek, country, token); }
        catch (InvalidOperationException) { return LocalRadioCapabilities.Parse("", band, mediaTek, country); }
    }

    private void OpenLocalAccessPoint(NetworkSettingsDialog owner, NetworkConfig config, string section,
        LocalRadioCapabilities capability, string? radio)
    {
        var dialog = CreateNetworkDialog("Точка доступа Wi-Fi");
        dialog.Owner = owner;
        var ssid = dialog.Field("SSID", config.Get(section, "ssid"));
        string encryption = config.Get(section, "encryption") ?? "none";
        string[] securityModes = capability.Security.Prepend(encryption).Distinct(StringComparer.Ordinal).ToArray();
        var security = dialog.Select("Режим защиты Wi-Fi", new ComboBox { ItemsSource = securityModes, SelectedItem = encryption });
        if (securityModes.Length == 1) dialog.Explain("Другие режимы защиты не подтверждены работающим hostapd на этом радио.");
        var key = new PasswordBox { MinHeight = 28, MaxLength = 63 };
        dialog.Explain("Новый пароль WPA Personal. Пустое поле сохраняет действующий пароль.");
        dialog.Add(key);
        var enabled = LocalCheck(dialog, "Точка доступа включена", !LocalNetworkSettings.Flag(config.Get(section, "disabled")));
        var hidden = LocalCheck(dialog, "Скрыть имя сети", LocalNetworkSettings.Flag(config.Get(section, "hidden")));
        var isolation = LocalCheck(dialog, "Изолировать клиентов этой точки", LocalNetworkSettings.Flag(config.Get(section, "isolate")));
        hidden.IsEnabled = LocalNetworkSettings.CanSetApFlag(config, section, "hidden");
        isolation.IsEnabled = LocalNetworkSettings.CanSetApFlag(config, section, "isolate");
        if (radio is not null && config.Get(radio, "type") == "mtk")
            dialog.Explain("Перезагрузка Wi-Fi может временно нарушить связь с узлами Mesh.");
        dialog.Button("QR выбранной сети", _ =>
        {
            new WifiQr(ssid.Text) { Owner = dialog }.ShowDialog();
            return Task.CompletedTask;
        });
        dialog.ApplyButton("Сохранить настройки точки Wi-Fi", () =>
            LocalNetworkSettings.AccessPoint(config, section, ssid.Text, key.Password, (string)security.SelectedItem,
                enabled.IsChecked == true, hidden.IsChecked == true, isolation.IsChecked == true, capability.Security));
        dialog.ShowDialog();
    }

    private void OpenLocalRadio(NetworkSettingsDialog owner, NetworkConfig config, string radio, LocalRadioCapabilities capability)
    {
        var dialog = CreateNetworkDialog("Радиомодуль Wi-Fi");
        dialog.Owner = owner;
        bool mediaTek = config.Get(radio, "type") == "mtk";
        dialog.Explain($"{radio} · {LocalNetworkSettings.RadioBand(config, radio)} · регион {config.Get(radio, "country") ?? "по умолчанию"}");
        var enabled = LocalCheck(dialog, "Радиомодуль включён", !LocalNetworkSettings.Flag(config.Get(radio, "disabled")));
        string currentWidth = config.Get(radio, "htmode") ?? "";
        string currentChannel = config.Get(radio, "channel") ?? "auto";
        string currentPower = config.Get(radio, "txpower") ?? "";
        string[] widths = capability.AvailableWidths(currentWidth).ToArray();
        var width = dialog.Select("Стандарт и ширина (HT/VHT/HE, МГц)", new ComboBox
        {
            ItemsSource = widths, SelectedItem = currentWidth, IsEnabled = widths.Length > 1
        });
        var channel = dialog.Select("Канал (auto — авто)", new ComboBox());
        var power = mediaTek ? null : dialog.Select("Лимит мощности, дБм (пусто — по умолчанию)", new ComboBox());
        if (mediaTek)
        {
            dialog.Explain($"Мощность MediaTek в UCI (txpower): {(currentPower.Length == 0 ? "не указана" : currentPower)}. Доступно только чтение.");
            dialog.Explain("Применение настроек радио затронет все его точки доступа и может нарушить связь с узлами Mesh.");
        }
        var updating = false;
        width.SelectionChanged += (_, _) => RefreshChannels();
        channel.SelectionChanged += (_, _) => { if (!updating) RefreshPower(); };
        RefreshChannels();
        if (capability.Channels.Count == 0)
            dialog.Explain("Драйвер не подтвердил доступные каналы. Параметры канала и ширины сохранены.");
        else
            dialog.Explain("Выбор каналов учитывает текущий регион и исключает ручное назначение каналов DFS.");
        dialog.ApplyButton("Сохранить параметры радио", () => capability.Build(config, radio, (string)channel.SelectedItem,
            (string)width.SelectedItem, power?.SelectedItem as string ?? currentPower, enabled.IsChecked == true));
        dialog.ShowDialog();

        void RefreshChannels()
        {
            string picked = channel.SelectedItem as string ?? currentChannel;
            string mode = (string)width.SelectedItem;
            var choices = capability.Channels.Where(item => capability.CanUse(item, mode))
                .Select(LocalRadioCapabilities.ChannelName).ToList();
            if (!mediaTek && choices.Count > 0) choices.Insert(0, "auto");
            if (mode == currentWidth || choices.Count == 0) choices.Insert(0, currentChannel);
            string[] available = choices.Distinct(StringComparer.Ordinal).ToArray();
            updating = true;
            channel.ItemsSource = available;
            channel.SelectedItem = available.Contains(picked) ? picked : available[0];
            channel.IsEnabled = available.Length > 1;
            updating = false;
            RefreshPower();
        }

        void RefreshPower()
        {
            if (power is null) return;
            string picked = power.SelectedItem as string ?? currentPower;
            string selectedChannel = (string)channel.SelectedItem;
            var values = capability.SupportedPowers(selectedChannel, (string)width.SelectedItem)
                .Select(value => value.ToString(CultureInfo.InvariantCulture))
                .Prepend("").ToList();
            if ((string)width.SelectedItem == currentWidth && selectedChannel == currentChannel) values.Insert(0, currentPower);
            string[] available = values.Distinct(StringComparer.Ordinal).ToArray();
            power.ItemsSource = available;
            power.SelectedItem = available.Contains(picked) ? picked : "";
            power.IsEnabled = available.Length > 1;
        }
    }
}

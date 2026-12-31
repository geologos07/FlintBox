// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    private void AppendLocalLan(NetworkSettingsDialog dialog)
    {
        dialog.Button("Интерфейс и мост LAN", async token =>
        {
            var config = await dialog.Read("network", token);
            var lan = LocalLan.Read(config);
            dialog.Explain($"IPv4 интерфейса LAN: {lan.Address}/{lan.Prefix} · маска {lan.Mask}");
            dialog.Explain($"Устройство интерфейса: {lan.Device ?? "не определено"}");
            string[] bridge = config.Sections("device").Where(section =>
                lan.Device is not null && config.Get(section, "name") == lan.Device && config.Get(section, "type") == "bridge").ToArray();
            if (bridge.Length == 1 && config.Get(bridge[0], "ports") is string ports)
                dialog.Explain($"Порты моста: {string.Join(", ", LocalNetworkSettings.Items(ports))}");
            var address = dialog.Field("IPv4 роутера в LAN", lan.Address);
            var mask = dialog.Field("Маска IPv4", lan.Mask);
            dialog.Explain("При переходе на другую подсеть заранее добавьте свободный IPv4 новой подсети на тот же адаптер Windows. Сохраните текущий адрес ПК для возможного отката. Роутер сохранит изменение только после подтверждения по SSH на новом IPv4.");
            dialog.Button("Проверить и изменить IPv4 LAN", async applyToken =>
                dialog.ShowMessage(await ApplyLanMigration(dialog, config, address.Text.Trim(), mask.Text.Trim(), applyToken)));
        });
        dialog.Button("Настройки DHCP", async token =>
        {
            var dhcp = await dialog.Read("dhcp", token);
            string section = RequireSection(dhcp, "dhcp", entry => dhcp.Get(entry, "interface") == "lan");
            var network = await dialog.Read("network", token);
            var lan = LocalLan.Read(network);
            dialog.Explain($"Подсеть LAN определяется адресом {lan.Address}/{lan.Prefix}. Смещение отсчитывается от адреса сети.");
            var start = dialog.Field("Смещение первого адреса", dhcp.Get(section, "start"));
            var size = dialog.Field("Число адресов в пуле", dhcp.Get(section, "limit"));
            var lease = dialog.Field("Срок аренды", dhcp.Get(section, "leasetime"));
            var enabled = LocalCheck(dialog, "DHCP включён", !LocalNetworkSettings.Flag(dhcp.Get(section, "ignore")));
            var dynamic = LocalCheck(dialog, "Выдавать адреса клиентам без привязок",
                LocalNetworkSettings.Flag(dhcp.Get(section, "dynamicdhcp"), fallback: true));
            dialog.Button("Сохранить параметры DHCP", async applyToken =>
            {
                var edit = new NetworkEdit(dhcp).Set(section, "ignore", enabled.IsChecked == true ? "0" : "1");
                bool poolChanged = start.Text != (dhcp.Get(section, "start") ?? "") ||
                    size.Text != (dhcp.Get(section, "limit") ?? "") || lease.Text != (dhcp.Get(section, "leasetime") ?? "");
                if (enabled.IsChecked == true || poolChanged)
                {
                    if ((await dialog.Read("network", applyToken)).Digest != network.Digest)
                        throw new InvalidDataException("Параметры LAN изменились. Откройте настройки DHCP заново.");
                    lan.ValidatePool(start.Text, size.Text, lease.Text);
                    edit.Set(section, "start", start.Text).Set(section, "limit", size.Text).Set(section, "leasetime", lease.Text);
                }
                if ((dynamic.IsChecked == true) != LocalNetworkSettings.Flag(dhcp.Get(section, "dynamicdhcp"), fallback: true))
                    edit.Set(section, "dynamicdhcp", dynamic.IsChecked == true ? "1" : "0");
                dialog.ShowMessage(await dialog.Apply(dialog, edit.Build("Применить параметры DHCP для LAN?"), applyToken));
            });
        });
        dialog.Button("Статические привязки DHCP", async token =>
        {
            var dhcp = await dialog.Read("dhcp", token);
            RequireSection(dhcp, "dhcp", entry => dhcp.Get(entry, "interface") == "lan");
            var network = await dialog.Read("network", token);
            var lan = LocalLan.Read(network);
            dialog.Button("Добавить привязку", _ =>
            {
                OpenReservationForm(dialog, dhcp, network, lan, null, "", null);
                return Task.CompletedTask;
            });
            foreach (string entry in dhcp.Sections("host"))
            {
                string? address = dhcp.Get(entry, "ip");
                string? mac = dhcp.Get(entry, "mac");
                string? name = dhcp.Get(entry, "name");
                if (mac is null || LocalNetworkSettings.Items(mac).Length != 1 ||
                    !LocalNetworkSettings.SimpleReservation(dhcp, entry, mac))
                {
                    dialog.Explain($"{name ?? entry} · {mac ?? "MAC отсутствует"} · {address ?? "IPv4 отсутствует"} · расширенная запись");
                    continue;
                }
                dialog.Button($"{name ?? entry} · {mac} · {address ?? "IPv4 отсутствует"}", _ =>
                {
                    OpenReservationForm(dialog, dhcp, network, lan, entry, mac, address);
                    return Task.CompletedTask;
                });
            }
        });
    }

    private void AppendLocalDns(NetworkSettingsDialog dialog)
    {
        dialog.Button("Системный DNS и локальные имена", async token =>
        {
            var dhcp = await dialog.Read("dhcp", token);
            string resolver = RequireSection(dhcp, "dnsmasq", _ => true);
            string? existing = dhcp.Get(resolver, "server");
            var servers = dialog.Field("Серверы dnsmasq, разделённые пробелом или новой строкой", existing);
            servers.AcceptsReturn = true;
            servers.TextWrapping = TextWrapping.Wrap;
            servers.MaxHeight = 120;
            servers.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            servers.MaxLength = Math.Max(512, existing?.Length ?? 0);
            var noresolv = LocalCheck(dialog, "Использовать только указанные DNS-серверы",
                LocalNetworkSettings.Flag(dhcp.Get(resolver, "noresolv")));
            string? oldRebind = dhcp.Get(resolver, "rebind_protection");
            var rebind = oldRebind is null ? null : LocalCheck(dialog, "Защита от DNS rebinding",
                LocalNetworkSettings.Flag(oldRebind));
            if (rebind is null) dialog.Explain("Параметр защиты от DNS rebinding отсутствует в текущей конфигурации.");
            var localhost = rebind is null ? null : LocalCheck(dialog, "Разрешить ответы с loopback-адресом при включённой защите",
                LocalNetworkSettings.Flag(dhcp.Get(resolver, "rebind_localhost")));
            dialog.Explain("Изменения применяются к dnsmasq. Записи для отдельных доменов сохраняйте целиком. Если клиенты используют другой DNS-сервер, проверьте, что он обращается к dnsmasq за этими именами.");
            dialog.ApplyButton("Сохранить системный DNS", () =>
            {
                string[] values = LocalNetworkSettings.Items(servers.Text);
                string[] original = LocalNetworkSettings.Items(existing);
                bool changed = !values.SequenceEqual(original, StringComparer.Ordinal);
                if (noresolv.IsChecked == true && values.Length == 0 ||
                    changed && values.Length > Math.Max(original.Length, 20))
                    throw new InvalidDataException("Проверьте список DNS-серверов.");
                foreach (string value in values.Except(original, StringComparer.Ordinal))
                    LocalNetworkSettings.ValidateUpstream(value);
                var edit = new NetworkEdit(dhcp).Set(resolver, "noresolv", noresolv.IsChecked == true ? "1" : "0");
                if (changed)
                {
                    edit.Delete(resolver, "server");
                    foreach (string value in values.Distinct(StringComparer.Ordinal)) edit.Add(resolver, "server", value);
                }
                if (rebind is not null && (rebind.IsChecked == true) != LocalNetworkSettings.Flag(oldRebind))
                    edit.Set(resolver, "rebind_protection", rebind.IsChecked == true ? "1" : "0");
                if (localhost is not null && (localhost.IsChecked == true) != LocalNetworkSettings.Flag(dhcp.Get(resolver, "rebind_localhost")))
                    edit.Set(resolver, "rebind_localhost", localhost.IsChecked == true ? "1" : "0");
                return edit.Build("Применить системный DNS dnsmasq?");
            });
            dialog.Button("Добавить локальное имя", _ =>
            {
                OpenLocalDnsRecord(dialog, dhcp, null);
                return Task.CompletedTask;
            });
            foreach (string entry in dhcp.Sections("domain"))
            {
                string caption = $"{dhcp.Get(entry, "name") ?? entry} · {dhcp.Get(entry, "ip") ?? "IP отсутствует"}";
                if (!LocalNetworkSettings.EditableDnsRecord(dhcp, entry))
                {
                    dialog.Explain(caption);
                    continue;
                }
                dialog.Button(caption, _ =>
                {
                    OpenLocalDnsRecord(dialog, dhcp, entry);
                    return Task.CompletedTask;
                });
            }
        });
    }

    private void OpenLocalDnsRecord(NetworkSettingsDialog owner, NetworkConfig dhcp, string? section)
    {
        var dialog = CreateNetworkDialog("Локальная DNS-запись");
        dialog.Owner = owner;
        var name = dialog.Field("Имя хоста", section is null ? null : dhcp.Get(section, "name"));
        var address = dialog.Field("IPv4 или IPv6", section is null ? null : dhcp.Get(section, "ip"));
        dialog.ApplyButton("Сохранить запись", () => LocalNetworkSettings.DnsRecord(dhcp, section, name.Text, address.Text));
        if (section is not null)
            dialog.ApplyButton("Удалить запись", () => new NetworkEdit(dhcp).Delete(section)
                .Build($"Удалить локальную DNS-запись {dhcp.Get(section, "name") ?? section}?"));
        dialog.ShowDialog();
    }

    private void OpenReservationForm(NetworkSettingsDialog owner, NetworkConfig dhcp, NetworkConfig network, LocalLan lan,
        string? section, string mac, string? address)
    {
        var dialog = CreateNetworkDialog("Статическая привязка DHCP");
        dialog.Owner = owner;
        AppendReservationFields(dialog, dhcp, network, lan, section, mac, address);
        dialog.ShowDialog();
    }

    private void AppendReservationFields(NetworkSettingsDialog dialog, NetworkConfig dhcp, NetworkConfig network, LocalLan lan,
        string? section, string mac, string? address)
    {
        var macField = dialog.Field("MAC-адрес", mac);
        macField.IsReadOnly = mac.Length != 0;
        var ipField = dialog.Field("Резервируемый IPv4", address);
        var name = dialog.Field("Имя хоста DHCP", section is null ? null : dhcp.Get(section, "name"));
        dialog.Explain($"Допустим свободный адрес в LAN {lan.Address}/{lan.Prefix}. Имя DHCP можно оставить пустым.");
        dialog.Button("Сохранить привязку", async token =>
        {
            string selectedMac = NetworkInput.Mac(macField.Text.Trim());
            string selectedIp = NetworkInput.Ip4(ipField.Text.Trim());
            var plan = LocalNetworkSettings.Reservation(dhcp, selectedMac, selectedIp, name.Text, section, lan);
            if (data?.Clients.Any(client => client.Ip == selectedIp &&
                !client.Mac.Equals(selectedMac, StringComparison.OrdinalIgnoreCase)) == true)
                throw new InvalidDataException("Этот IPv4 уже имеется у другого устройства.");
            string? password = await ReservationPreflight(dialog, network, token);
            if (section is null || dhcp.Get(section, "ip") != selectedIp)
                await RequireNoBoundReservation(password, lan, selectedMac, token);
            await Operations.CheckReservedAddress(password, selectedIp, selectedMac, token);
            dialog.ShowMessage(await dialog.Apply(dialog, plan, token));
        });
        if (section is not null)
        {
            dialog.Button("Удалить привязку", async token =>
            {
                string selectedMac = NetworkInput.Mac(mac);
                LocalNetworkSettings.RequireLanReservation(dhcp, section, selectedMac, lan);
                string? password = await ReservationPreflight(dialog, network, token);
                await RequireNoBoundReservation(password, lan, selectedMac, token);
                dialog.ShowMessage(await dialog.Apply(dialog, new NetworkEdit(dhcp).Delete(section)
                    .Build($"Удалить статическую привязку DHCP для {selectedMac}?"), token));
            });
        }
    }

    private async Task<string?> ReservationPreflight(NetworkSettingsDialog dialog, NetworkConfig network, CancellationToken token)
    {
        if ((await dialog.Read("network", token)).Digest != network.Digest)
            throw new InvalidDataException("Параметры LAN изменились. Откройте редактор заново.");
        if (!GetOperationPassword(out string? password)) throw new OperationCanceledException();
        return password;
    }

    private async Task RequireNoBoundReservation(string? password, LocalLan lan, string mac, CancellationToken token)
    {
        await RequireNoBoundLimits(password, lan.Address, lan.Mask, mac, token);
    }

    private static CheckBox LocalCheck(NetworkSettingsDialog dialog, string title, bool value)
    {
        var check = new CheckBox { Content = title, IsChecked = value, Margin = new(0, 8, 0, 8) };
        dialog.Add(check);
        return check;
    }
}

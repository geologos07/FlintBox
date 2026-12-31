// SPDX-License-Identifier: MPL-2.0
using System.IO;

namespace FlintBox;

internal sealed record ClientKind(string Id, string Label, string Icon)
{
    internal static IReadOnlyList<ClientKind> All { get; } = Array.AsReadOnly<ClientKind>([
        new("computer", "Настольный компьютер", "\uE977"),
        new("phone", "Телефон", "\uE8EA"),
        new("pad", "Планшетный ПК", "\uE70A"),
        new("camera", "Камера", "\uE722"),
        new("watch", "Носимое устройство", "\uE823"),
        new("laptop", "Ноутбук", "\uE7F8"),
        new("printer", "Принтер", "\uE749"),
        new("sound", "Аудиоустройство", "\uE767"),
        new("television", "Телевизор", "\uE7F4"),
        new("smartappliances", "Умная техника", "\uE95E"),
        new("games", "Игровая консоль", "\uE7FC"),
        new("gateway", "Шлюз", "\uE968"),
        new("nas", "Сетевое хранилище (NAS)", "\uE838"),
        new("server", "Сервер", "\uE8E8"),
        new("switch", "Коммутатор", "\uE839"),
    ]);
}

internal sealed record ClientIdentity
{
    private readonly NetworkConfig config;
    private readonly string mac;
    private readonly string? section;

    internal string? Alias { get; }
    internal string? ClassId { get; }

    private ClientIdentity(NetworkConfig config, string mac, string? section)
    {
        this.config = config;
        this.mac = mac;
        this.section = section;
        if (section is null) return;
        Alias = config.Get(section, "alias");
        ClassId = config.Get(section, "class");
    }

    internal static ClientIdentity Read(NetworkConfig config, string mac)
    {
        if (config.Package != "gl-client")
            throw new InvalidDataException("Недоступна конфигурация клиентов Flint.");
        mac = NetworkInput.Mac(mac);

        string? match = null;
        foreach (string section in config.Sections("client"))
        {
            string? sectionMac = config.Get(section, "mac");
            if (sectionMac is null || !sectionMac.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Contains(mac, StringComparer.OrdinalIgnoreCase)) continue;

            if (match is not null || !string.Equals(sectionMac, mac, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MAC клиента указан неоднозначно. Обновите снимок конфигурации.");
            match = NetworkInput.Section(section);
        }

        return new ClientIdentity(config, mac, match);
    }

    internal NetworkPlan Build(string alias, string? classId)
    {
        string? proposedAlias = alias == (Alias ?? "") ? Alias : alias.Trim();
        if (proposedAlias == "" && proposedAlias != Alias) proposedAlias = null;

        bool aliasChanged = proposedAlias != Alias;
        bool classChanged = classId != ClassId;
        if (!aliasChanged && !classChanged)
            throw new InvalidDataException("Имя и тип клиента не изменились.");
        if (classChanged && classId is not null && !ClientKind.All.Any(kind => kind.Id == classId))
            throw new InvalidDataException("Выберите поддерживаемый тип устройства.");

        string target = section ?? "fbxclient_" + mac.Replace(":", "", StringComparison.Ordinal).ToLowerInvariant();
        var edit = new NetworkEdit(config);
        if (section is null) edit.Create(target, "client").Set(target, "mac", mac);
        if (aliasChanged)
        {
            if (proposedAlias is null) edit.Delete(target, "alias");
            else edit.Set(target, "alias", proposedAlias);
        }
        if (classChanged)
        {
            if (classId is null) edit.Delete(target, "class");
            else edit.Set(target, "class", classId);
        }

        return edit.Build($"Сохранить имя и тип клиента {mac}?") with
        {
            Verify = fresh => Matches(fresh, proposedAlias, classId)
        };
    }

    private bool Matches(NetworkConfig fresh, string? expectedAlias, string? expectedClass)
    {
        try
        {
            var actual = Read(fresh, mac);
            return actual.section is not null && actual.Alias == expectedAlias && actual.ClassId == expectedClass;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}

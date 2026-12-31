// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text.Json;
using System.Windows;

namespace FlintBox;

internal partial class FamilyWindow
{
    private static readonly TimeSpan WriteSnapshotLifetime = TimeSpan.FromSeconds(90);
    private readonly Func<bool> writeAllowed;
    private readonly Func<string, string, string, FamilyWriteValue?, CancellationToken, Task<string>>? runAdapter;
    private readonly Func<string, bool> confirmWrite;
    private EditableService? editableProfile;
    private bool writeRunning;

    private sealed class EditableService(string target, FamilyWriteTransport transport, Func<bool> permitted)
    {
        internal string Target { get; } = target;
        internal FamilyWriteTransport Transport { get; } = transport;
        internal FamilyTransaction<FamilyWriteValue> Transaction { get; } = new(transport, permitted, TimeProvider.System);
        internal FamilyWriteSnapshot? View { get; set; }
        internal DateTimeOffset ExpiresAt { get; set; }
        internal (FamilyRevision<FamilyWriteValue> After, FamilyWriteValue Before)? Undo { get; set; }
        internal (FamilyWriteValue Desired, FamilyWriteValue Before)? Pending { get; set; }
    }

    private bool CurrentTarget(string mac) => (Clients.SelectedItem as ClientChoice)?.Mac == mac &&
        observedClients().Where(client => FamilyProfilesView.CanonicalMac(client.Mac) == mac).Take(2).ToArray()
            is [var current] && ConfirmedClient(current);

    private static bool ConfirmedClient(Client client) => client.Status == "В сети" ||
        client.Status == "Подключён по Wi-Fi" && client.AccessPoint is "Flint 2" or "MikroTik AP";

    private EditableService? Adapter(string kind, string target)
    {
        if (runAdapter is null) return null;
        if (editableProfile?.Target == target) return editableProfile;
        var service = new EditableService(target, new(runAdapter, kind, target),
            () => writeAllowed() && CurrentTarget(target));
        editableProfile = service;
        return service;
    }

    private async void ReadEditableProfile(object sender, RoutedEventArgs e)
    {
        RefreshClients();
        if (Clients.SelectedItem is not ClientChoice { Mac: string mac } || !CurrentTarget(mac))
        {
            ProfileWriteState.Text = "Выберите однозначно подтверждённое устройство.";
            return;
        }
        await ReadEditable(Adapter("profile", mac), ProfileWriteState);
    }

    private async Task ReadEditable(EditableService? service, System.Windows.Controls.TextBlock status)
    {
        if (service is null)
        {
            status.Text = "Адаптер записи недоступен.";
            return;
        }
        await Refresh(message =>
        {
            service.View = null;
            status.Text = message;
            UpdateWriteActions();
        }, service.Transaction.Reconcile, _ =>
        {
            if (!CurrentTarget(service.Target))
            {
                status.Text = "Регистрация устройства изменилась во время чтения.";
                return;
            }
            ShowEditable(service, loadDraft: true);
        });
        if (!closed && service.View is null)
            status.Text += " Запись требует совместимого адаптера и проверки полномочий.";
    }

    private void ShowEditable(EditableService service, bool loadDraft)
    {
        var view = service.View = service.Transport.Snapshot;
        if (view is null) return;
        service.ExpiresAt = DateTimeOffset.UtcNow + WriteSnapshotLifetime;
        if (service.Undo is { } undo && undo.After != view.State) service.Undo = null;
        if (service.Pending is { } pending && view.State.Effective)
        {
            if (view.State.Value == pending.Desired) service.Undo = (view.State, pending.Before);
            service.Pending = null;
        }
        var value = view.State.Value;
        if (loadDraft)
        {
            Categories.ItemsSource = view.Categories;
            if (value.Name is not null)
            {
                DraftName.Text = value.Name;
                Categories.Text = value.Category ?? "";
                intervals.Clear();
                intervals.AddRange(value.ReadSchedule().Select(window => new Choice<FamilyDowntime>(window, IntervalLabel(window))));
                Intervals.ItemsSource = intervals.ToArray();
            }
        }
        string acl = view.Acl switch
        {
            FamilyAclDecision.Allowed => "разрешает поток до семейных ограничений",
            FamilyAclDecision.Denied => "запрещает поток независимо от семейного профиля",
            _ => "не подтверждён"
        };
        ProfileWriteState.Text = $"{service.Target} · {Describe(value)}\nACL FlintBox {acl}. " +
            (view.RouterClock is { } routerClock ? $"Часы роутера {routerClock:ddd HH:mm zzz}." : "Часы роутера не подтверждены.") +
            " Профиль действует в текущем сеансе работы роутера." +
            (view.Writable && view.State.Effective ? "" : " Запись заблокирована.");
        UpdateWriteActions();
    }

    private static string Describe(FamilyWriteValue value) => value.Name is null ? "семейный профиль отсутствует"
        : $"{value.Name} · категория {value.Category ?? "без фильтра категории"} · " +
            (string.IsNullOrEmpty(value.Schedule) ? "без расписания" : string.Join(", ", value.ReadSchedule().Select(IntervalLabel)));

    private FamilyWriteValue? ProfileDraft()
    {
        string name = DraftName.Text.Trim();
        string category = Categories.Text.Trim();
        if (name.Length is 0 or > 64 || name.Any(char.IsControl) ||
            (category.Length > 0 && editableProfile?.View?.Categories.Contains(category, StringComparer.Ordinal) != true) ||
            (category.Length == 0 && intervals.Count == 0))
            return null;
        return FamilyWriteValue.Profile(name, category.Length == 0 ? null : category, intervals.Select(choice => choice.Value));
    }

    private bool CanEdit(EditableService? service) => service is { View: { Writable: true, State.Effective: true } } &&
        DateTimeOffset.UtcNow < service.ExpiresAt && sessionCurrent() && writeAllowed() &&
        CurrentTarget(service.Target);

    private void UpdateWriteActions()
    {
        if (ApplyFamilyProfile is null || UndoFamilyProfile is null) return;
        bool profileReady = !writeRunning && CanEdit(editableProfile);
        ApplyFamilyProfile.IsEnabled = profileReady && ProfileDraft() is not null;
        UndoFamilyProfile.IsEnabled = profileReady && editableProfile?.Undo is not null;
    }

    private void ExpireWriteSnapshots(bool disconnected)
    {
        if (writeRunning) return;
        if (editableProfile is { View: not null } profile &&
            (disconnected || DateTimeOffset.UtcNow >= profile.ExpiresAt))
        {
            profile.View = null;
            ProfileWriteState.Text = "Снимок записи устарел. Прочитайте профиль заново.";
        }
        if (disconnected)
        {
            editableProfile = null;
        }
        UpdateWriteActions();
    }

    private async void WriteProfile(object sender, RoutedEventArgs e) => await WriteEditable(editableProfile, ProfileDraft(), false);
    private async void RestoreProfile(object sender, RoutedEventArgs e) => await WriteEditable(editableProfile, null, true);
    private async Task WriteEditable(EditableService? service, FamilyWriteValue? desired, bool restore)
    {
        if (writeRunning || !CanEdit(service) || service?.View is not { } view) return;
        if (restore) desired = service.Undo?.Before;
        if (desired is null) return;
        var status = ProfileWriteState;
        string diff = $"Клиент {service.Target}\nТекущий профиль · {Describe(view.State.Value)}\nНовый профиль · {Describe(desired)}\n" +
              "Фильтр по адресам и расписание ограничивают пересылаемый IPv4-трафик клиента. Действующий ACL сохраняется. " +
              "По окончании интервала приложение клиента может повторить отправку. Профиль действует до перезапуска роутера.";
        if (!confirmWrite($"{Device.Text}\n{diff}\n\nРазрешить одну операцию?") || !CanEdit(service)) return;

        writeRunning = true;
        Sections.IsEnabled = false;
        status.Text = "Проверяем снимок и применяем разрешённое изменение…";
        try
        {
            var result = restore
                ? await service.Transaction.Restore(view.State, desired, service.ExpiresAt, lifetime.Token)
                : await service.Transaction.Apply(new(view.State, desired, service.ExpiresAt), lifetime.Token);
            if (service.Transaction.LastVerified is { } verified && sessionCurrent())
            {
                service.Undo = restore ? null : (verified, view.State.Value);
                ShowEditable(service, loadDraft: true);
            }
            else if (result != FamilyChangeStatus.Unchanged)
            {
                if (result == FamilyChangeStatus.Unknown && service.Transaction.Dispatched && !restore)
                    service.Pending = (desired, view.State.Value);
                service.View = null;
            }
            string message = result switch
            {
                FamilyChangeStatus.Confirmed => "Изменение подтверждено повторным чтением.",
                FamilyChangeStatus.Restored => "Исходная настройка восстановлена и подтверждена.",
                FamilyChangeStatus.Unchanged => "Такая настройка уже действует.",
                FamilyChangeStatus.Conflict => "Настройки или список доступных вариантов изменились. Прочитайте свежий снимок.",
                FamilyChangeStatus.Stale => "Снимок устарел. Прочитайте свежий снимок.",
                FamilyChangeStatus.Forbidden => "Право на изменение, достоверность источников или защита сеанса не подтверждены.",
                _ => "Результат не подтверждён. Перед следующей операцией перечитайте фактическое состояние."
            };
            status.Text = service.View is null ? message : $"{status.Text}\n{message}";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or
            OperationCanceledException or JsonException or KeyNotFoundException or FormatException)
        {
            if (service.Transaction.Dispatched && !restore) service.Pending = (desired, view.State.Value);
            service.View = null;
            status.Text = "Результат не подтверждён. Перед следующей операцией перечитайте фактическое состояние.";
        }
        finally
        {
            writeRunning = false;
            Sections.IsEnabled = true;
            UpdateWriteActions();
        }
    }

    private static void CheckWriteOffline()
    {
        const string mac = "02:00:00:00:00:02";
        var client = new Client("Клиент", "192.0.2.2", mac, "В сети", "", "", "", null, null, null, null, null, false);
        FamilyWriteValue profile = FamilyWriteValue.Empty;
        bool allowed = true, ambiguous = false, approve = false;
        int profileVersion = 0, permissions = 0;
        static string Revision(int version) => version.ToString("x64");
        Task<string> Fixture(string kind, string target, string revision, FamilyWriteValue? value, CancellationToken _)
        {
            if (target != mac) throw new InvalidOperationException("Некорректная цель семейной операции.");
            if (value is not null)
            {
                if (revision != Revision(profileVersion)) return Task.FromResult("FBX_FAMILY conflict");
                profile = value;
                profileVersion++;
                return Task.FromResult("FBX_FAMILY accepted");
            }
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                schema = 1, kind, target, revision = Revision(profileVersion), writable = true,
                effective = true, value = profile, categories = new[] { "game" }, acl = "allowed", clock = DateTimeOffset.UtcNow
            }, FamilyWriteSnapshot.WireJson));
        }

        var window = new FamilyWindow("Синтетическое устройство", () => true,
            () => ambiguous ? [client, client] : [client],
            _ => Task.FromResult(new FamilyProfilesView(false, [], ["game"])),
            (_, _, _) => Task.FromException<FamilyAghView>(new AdGuardAccessException()),
            () => false, () => throw new InvalidOperationException(), () => allowed, Fixture, mac,
            _ => { permissions++; return approve; });
        try
        {
            window.ReadEditableProfile(window, new());
            window.Categories.Text = "game";
            window.AddInterval(window, new());
            if ((window.Clients.SelectedItem as ClientChoice)?.Mac != mac || !window.ApplyFamilyProfile.IsEnabled)
                throw new InvalidOperationException("Семья WPF: выбор из карточки и готовность профиля к применению.");
            window.WriteProfile(window, new());
            if (profileVersion != 0 || permissions != 1)
                throw new InvalidOperationException("Семья WPF: отказ оператора останавливает запись.");
            approve = true;
            ambiguous = true;
            window.WriteProfile(window, new());
            ambiguous = false;
            allowed = false;
            window.WriteProfile(window, new());
            allowed = true;
            if (profileVersion != 0 || permissions != 1)
                throw new InvalidOperationException("Семья WPF: неоднозначная идентичность или запрет записи.");
            window.WriteProfile(window, new());
            if (profileVersion != 1 || permissions != 2 || profile.Category != "game" || profile.ReadSchedule().Length != 1 ||
                !window.UndoFamilyProfile.IsEnabled)
                throw new InvalidOperationException("Семья WPF: применение профиля и независимое чтение расписания.");
            window.RestoreProfile(window, new());
            if (profileVersion != 2 || profile != FamilyWriteValue.Empty || permissions != 3 || window.UndoFamilyProfile.IsEnabled)
                throw new InvalidOperationException("Семья WPF: отдельное право на возврат предыдущего профиля.");
        }
        finally { window.Close(); }
    }
}

// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;

public partial class MainWindow
{
    internal void OpenClientNetwork(Client client)
    {
        if(session is null || failed) return;
        var dialog=CreateNetworkDialog("Настройки клиента");
        dialog.Explain($"{client.Name} · {client.Ip} · {client.Mac}");
        ClientIdentity? identity = null;
        TextBox? alias = null;
        ComboBox? kind = null;
        dialog.Button("Имя и тип",async ct=>{
            var config = await dialog.Read("gl-client",ct);
            identity = ClientIdentity.Read(config, client.Mac);
            if (alias == null)
            {
                alias = dialog.Field("Имя в списке клиентов");
                kind = dialog.Select("Тип устройства", new ComboBox
                {
                    ItemTemplate = (DataTemplate)dialog.FindResource("Flint.ClientKind"),
                    SelectedValuePath = nameof(ClientKind.Id), MaxDropDownHeight = 350
                });
                System.Windows.Controls.TextSearch.SetTextPath(kind, nameof(ClientKind.Label));
                dialog.Confirmed = fresh =>
                {
                    if (fresh.Package != "gl-client") return;
                    identity = ClientIdentity.Read(fresh, client.Mac);
                    alias.Text = identity.Alias ?? "";
                    FillClientKinds(kind, identity.ClassId);
                };
                dialog.ApplyButton("Сохранить имя и тип", () =>
                {
                    if (kind.SelectedItem is not ClientKind choice)
                        throw new InvalidDataException("Выберите тип устройства или «Не указан».");
                    return identity.Build(alias.Text, choice.Id.Length == 0 ? (identity.ClassId == "" ? "" : null) : choice.Id);
                });
            }
            alias.Text = identity.Alias ?? "";
            FillClientKinds(kind!, identity.ClassId);
            dialog.ShowMessage("");
            alias.BringIntoView();
        });
        AppendClientAccess(dialog,client);
        AppendClientReservation(dialog,client);
        dialog.ShowDialog();
    }

    private static void FillClientKinds(ComboBox picker, string? current)
    {
        var items = new List<ClientKind> { new("", "Не указан", "\uE772") };
        items.AddRange(ClientKind.All);
        if (!string.IsNullOrEmpty(current) && items.All(kind => kind.Id != current))
            items.Add(new(current, "Другой тип · оставить без изменений", "\uE772"));
        picker.ItemsSource = items;
        picker.SelectedValue = current ?? "";
    }

    private static void CheckClientKindPicker()
    {
        var picker = new ComboBox { SelectedValuePath = nameof(ClientKind.Id),
            ItemTemplate = (DataTemplate)Application.Current.FindResource("Flint.ClientKind") };
        FillClientKinds(picker, null);
        if (picker.Items.Count != 16 || picker.SelectedIndex != 0) throw new InvalidDataException("Empty class");
        picker.SelectedValue = "phone";
        if (picker.SelectedItem is not ClientKind { Label: "Телефон" }) throw new InvalidDataException("Phone class");
        FillClientKinds(picker, "other-vendor");
        if (picker.SelectedIndex != 16) throw new InvalidDataException("Unknown class");
        FillClientKinds(picker, "printer");
        if (picker.SelectedIndex != 7 || picker.Items.Count != 16) throw new InvalidDataException("Current class");
    }

    partial void AppendClientReservation(NetworkSettingsDialog dialog,Client client);

    private static string? FindClientSection(NetworkConfig config,string type,string mac)
    {
        var sections=config.Sections(type)
            .Where(section=>(config.Get(section,"mac")??"").Split(' ',StringSplitOptions.RemoveEmptyEntries)
                .Contains(mac,StringComparer.OrdinalIgnoreCase)).ToArray();
        return sections.Length switch{
            0=>null,
            1=>sections[0],
            _=>throw new InvalidDataException("MAC встречается в нескольких секциях. Устраните неоднозначность.")
        };
    }

}


// SPDX-License-Identifier: MPL-2.0
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FlintBox;

// A request must never change the displayed position before the router confirms it.
public sealed class ClientSwitch : ToggleButton
{
    public event RoutedEventHandler? ChangeRequested;
    protected override void OnToggle() => ChangeRequested?.Invoke(this,new RoutedEventArgs());
}

public partial class ClientDashboard : UserControl
{
    internal event Action<ClientDashboardRow>? ShowClient, EditReservation;
    internal event Action<ClientPanelAction,ClientDashboardRow?>? Requested;
    internal bool Bits { get; private set; }
    internal int RowCount => Online.Items.Count+Offline.Items.Count+Other.Items.Count;
    internal ClientDashboardRow[] Clients { get; private set; }=[];
    // A row lives for as long as its MAC is in the group. Replacing ItemsSource on
    // every telemetry sample resets WPF selection, focus and the whole visual tree.
    sealed class ClientItem(ClientDashboardRow initial) : INotifyPropertyChanged
    {
        public ClientDashboardRow Value { get; private set; }=initial;
        public string Mac => Value.Mac;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Update(ClientDashboardRow row)
        {
            if(Value==row)return;
            Value=row;
            PropertyChanged?.Invoke(this,new(nameof(Value)));
        }
    }

    ClientPanelSnapshot? snapshot;
    Client[] devices=[];
    bool writable;

    static readonly SolidColorBrush ActiveNotice=new(Color.FromRgb(14,65,68));

    public ClientDashboard()
    {
        InitializeComponent();
        foreach(var grid in new[]{Online,Offline,Other})
        {
            grid.IsReadOnly=true;
            grid.AutoGenerateColumns=false;
            grid.CanUserReorderColumns=false;
            grid.CanUserSortColumns=false;
            grid.RowHeight=56;
            grid.FontSize=13;
            grid.SelectionMode=DataGridSelectionMode.Single;
            grid.SelectedValuePath="Mac";
            grid.ItemsSource=new ObservableCollection<ClientItem>();
            grid.MouseDoubleClick+=(_,e)=>{
                if(e.OriginalSource is not DependencyObject source ||
                    ItemsControl.ContainerFromElement(grid,source) is not DataGridRow {Item: ClientItem item})return;
                for(var element=source; element is Visual && element is not DataGridRow; element=VisualTreeHelper.GetParent(element))
                    if(element is ButtonBase)return;
                ShowClient?.Invoke(item.Value);
            };
            void Add(string header,string template,double width,double weight=0) =>
                grid.Columns.Add(new DataGridTemplateColumn {Header=header,CellTemplate=(DataTemplate)Resources[template],
                    MinWidth=width,Width=weight>0 ? new DataGridLength(weight,DataGridLengthUnitType.Star) : new DataGridLength(width)});
            Add("Имя","Identity",136,1.45);
            Add("Подключение","Access",112,1.15);
            Add("IP + MAC","Address",141,1.4);
            Add("Скорость","Rate",115,1.14);
            Add("Трафик","Volume",115,1.14);
            Add("Резерв IP","Reserved",78);
            Add("Блокировка","Blocked",93);
            Add("Ещё","Actions",55);
            Add("Радиолиния","Radio",230);
            Add("Точка · Мбит/с","RadioRates",174);
        }
        UpdateUnitCaption();
    }

    internal void Present(IEnumerable<Client> observed,ClientPanelSnapshot? state,bool editable,string message)
    {
        devices=observed.ToArray();
        snapshot=state;
        writable=editable && Profile.Valid(state?.OwnIp);
        AccessMode.Text="Контроль доступа · "+(state?.Mode switch {"black"=>"Чёрный список","white"=>"Белый список","off"=>"Выкл.",_=>"—"});
        AutoRemove.IsChecked=state?.AutoRemove;
        AutoRemove.IsEnabled=writable && state?.AutoRemove!=null;
        AutoRemove.ToolTip=state?.AutoRemove switch {true=>"Включено",false=>"Выключено",_=>"Состояние недоступно"};
        ResetTraffic.IsEnabled=writable;
        StatusLine.Text=message.Length>0 ? message : state?.AutoRemove switch {
            true=>"●   Автоматическое удаление отключенных клиентов включено",
            false=>"Автоматическое удаление отключенных клиентов выключено",
            _=>"Настройка автоудаления недоступна"
        };
        bool enabled=state?.AutoRemove==true && message.Length==0;
        Notice.Background=enabled ? ActiveNotice : (Brush)FindResource("Flint.Field");
        StatusLine.Foreground=(Brush)FindResource(enabled?"Flint.Accent":"Flint.Muted");
        Rebuild();
    }

    void Rebuild()
    {
        if(Other==null)return;
        Clients=ClientDashboardModel.Build(devices,snapshot,writable,Bits,Query.Text,Sort.SelectedIndex);
        void Fill(Expander section,DataGrid grid,ClientGroup group,string caption)
        {
            var rows=Clients.Where(r=>r.Group==group).ToArray();
            var items=(ObservableCollection<ClientItem>)grid.ItemsSource;
            var incoming=rows.ToDictionary(r=>r.Mac,StringComparer.OrdinalIgnoreCase);
            for(int i=items.Count-1;i>=0;i--)
                if(!incoming.ContainsKey(items[i].Mac))items.RemoveAt(i);

            for(int i=0;i<rows.Length;i++)
            {
                var row=rows[i];
                if(i>=items.Count || !StringComparer.OrdinalIgnoreCase.Equals(items[i].Mac,row.Mac))
                {
                    int old=i+1;
                    while(old<items.Count && !StringComparer.OrdinalIgnoreCase.Equals(items[old].Mac,row.Mac))old++;
                    if(old<items.Count)items.Move(old,i);
                    else items.Insert(i,new ClientItem(row));
                }
                items[i].Update(row);
            }
            string header=$"{caption}   ({rows.Length})";
            if(!Equals(section.Header,header))section.Header=header;
            grid.Visibility=rows.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        }
        Fill(OnlineGroup,Online,ClientGroup.Online,"Клиенты в сети");
        Fill(OfflineGroup,Offline,ClientGroup.Offline,"Отключённые клиенты");
        Fill(OtherGroup,Other,ClientGroup.Unknown,"Подключение не подтверждено");
        // An unavailable snapshot is not evidence that the offline cache is empty.
        OfflineGroup.Visibility=Offline.Items.Count>0 || snapshot?.AutoRemove==false
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateUnknownVisibility();
    }

    void UpdateUnknownVisibility()
    {
        OtherGroup.Visibility=ShowUnknown.IsChecked==true && Other.Items.Count>0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    void ToggleUnknown(object sender,RoutedEventArgs e)
    {
        ShowUnknown.IsChecked=ShowUnknown.IsChecked!=true;
        UpdateUnknownVisibility();
    }
    void SortChanged(object sender,SelectionChangedEventArgs e)=>Rebuild();
    void SearchChanged(object sender,TextChangedEventArgs e)=>Rebuild();
    void OpenSettings(object sender,RoutedEventArgs e)=>Preferences.IsOpen=true;
    void UpdateUnitCaption()=>ChangeUnits.Content="Переключить единицу измерения скорости  ·  "+(Bits?"бит/с → Б/с":"Б/с → бит/с");
    void Units(object sender,RoutedEventArgs e)
    {
        Bits=!Bits;
        UpdateUnitCaption();
        Rebuild();
        Preferences.IsOpen=false;
    }
    void ChangeAuto(object sender,RoutedEventArgs e)
    {
        Preferences.IsOpen=false;
        Requested?.Invoke(ClientPanelAction.AutoRemove,null);
    }
    void Reset(object sender,RoutedEventArgs e)
    {
        Preferences.IsOpen=false;
        Requested?.Invoke(ClientPanelAction.Reset,null);
    }
    void Reserve(object sender,RoutedEventArgs e)=>EditReservation?.Invoke(((ClientItem)((FrameworkElement)sender).DataContext).Value);
    void Block(object sender,RoutedEventArgs e)=>Requested?.Invoke(ClientPanelAction.Block,((ClientItem)((FrameworkElement)sender).DataContext).Value);
    void Details(object sender,RoutedEventArgs e)=>ShowClient?.Invoke(((ClientItem)((FrameworkElement)sender).DataContext).Value);
}

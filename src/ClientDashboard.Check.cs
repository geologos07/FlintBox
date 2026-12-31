// SPDX-License-Identifier: MPL-2.0
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace FlintBox;
public partial class ClientDashboard
{
    internal void CheckOffline()
    {
        const string mac="02:00:00:00:00:01";
        var sample=new ClientPanelSnapshot([new(mac,"ПК","192.0.2.12",true,2,123,246,337,789)],
            true,"black","192.0.2.12",new Dictionary<string,string>(),new HashSet<string>());
        Present([],sample,true,"");
        if(AutoRemove.IsChecked!=true || !AutoRemove.IsEnabled || Online.Items.Count!=1 || !Clients[0].Self)
            throw new InvalidOperationException("Client settings");
        int requested=0;
        void Observe(ClientPanelAction op,ClientDashboardRow? row){if(op==ClientPanelAction.AutoRemove)requested++;}
        Requested+=Observe;
        try
        {
            var peer=new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(AutoRemove);
            ((System.Windows.Automation.Provider.IToggleProvider)peer).Toggle();
            if(requested!=1 || AutoRemove.IsChecked!=true)throw new InvalidOperationException("Client switch");
        }
        finally { Requested-=Observe; }
        Query.Text="невозможно";
        if(RowCount!=0)throw new InvalidOperationException("Client filter");
        Query.Text="";
        Sort.SelectedIndex=3;
        OnlineGroup.IsExpanded=false;
        Units(this,new());
        Present([],sample with {AutoRemove=false},true,"");
        if(AutoRemove.IsChecked!=false || !Bits || OnlineGroup.IsExpanded || Sort.SelectedIndex!=3 ||
            !Clients[0].Down.Contains("бит/с"))throw new InvalidOperationException("Client refresh");
        OnlineGroup.IsExpanded=true;
        Sort.SelectedIndex=0;
        Units(this,new());
        CheckGroupVisibility(sample);
        CheckStableRefresh(sample);
        var station = MikroTik.Parse($"station\t{mac}\twifi1\t-50\t130000000\t144000000\nend\n").Single();
        Present([station], sample, false, "");
        if (Online.Items.Count != 1 || ((ClientItem)Online.Items[0]).Value.Rates != "RX 130  /  TX 144")
            throw new InvalidOperationException("MikroTik radio rates are missing or reversed.");
        Present([station with { RxMbps = null, TxMbps = null }], sample, false, "");
        if (((ClientItem)Online.Items[0]).Value.Rates != "RX —  /  TX —")
            throw new InvalidOperationException("Stale MikroTik radio rates.");
        Present([],null,false,"Нет связи");
        if(AutoRemove.IsChecked!=null || AutoRemove.IsEnabled || ResetTraffic.IsEnabled || RowCount!=0)
            throw new InvalidOperationException("Stale settings");
    }

    void CheckGroupVisibility(ClientPanelSnapshot sample)
    {
        var lease=new Client("Аренда","192.0.2.15","02:00:00:00:00:05","Только DHCP","—","—","—",null,null,null,null,null,false);
        var empty=sample with {Clients=[]};
        Present([lease],empty,false,"");
        if(OnlineGroup.Visibility!=Visibility.Visible || Online.Items.Count!=0 ||
            OfflineGroup.Visibility!=Visibility.Collapsed || OtherGroup.Visibility!=Visibility.Collapsed ||
            ShowUnknown.IsChecked!=false || Other.Items.Count!=1)
            throw new InvalidOperationException("Client group defaults");

        int commands=0;
        void Observe(ClientPanelAction op,ClientDashboardRow? row)=>commands++;
        Requested+=Observe;
        try
        {
            var peer=new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(ShowUnknown);
            var toggle=(System.Windows.Automation.Provider.IToggleProvider)peer;
            toggle.Toggle();
            Present([lease],empty with {AutoRemove=false},false,"");
            if(OfflineGroup.Visibility!=Visibility.Visible || OtherGroup.Visibility!=Visibility.Visible)
                throw new InvalidOperationException("Client group preferences");
            Present([],sample with {Clients=[sample.Clients[0] with {Online=false}]},false,"");
            if(OfflineGroup.Visibility!=Visibility.Visible || Offline.Items.Count!=1 ||
                OtherGroup.Visibility!=Visibility.Collapsed)
                throw new InvalidOperationException("Client offline records hidden");
            Present([lease],empty,false,"");
            if(OtherGroup.Visibility!=Visibility.Visible || OfflineGroup.Visibility!=Visibility.Collapsed)
                throw new InvalidOperationException("Client group refresh");
            toggle.Toggle();
            if(OtherGroup.Visibility!=Visibility.Collapsed || commands!=0 || AutoRemove.IsChecked!=true)
                throw new InvalidOperationException("Local display preference changed router state");
        }
        finally { Requested-=Observe; }
    }

    void CheckStableRefresh(ClientPanelSnapshot sample)
    {
        var firstOnline=sample.Clients[0];
        var secondOnline=firstOnline with {Mac="02:00:00:00:00:02",Name="Телефон",Ip="192.0.2.13",Rx=10};
        var firstOffline=firstOnline with {Mac="02:00:00:00:00:03",Online=false};
        var secondOffline=secondOnline with {Mac="02:00:00:00:00:04",Online=false};
        var firstOther=new Client("Первый сосед","192.0.2.15","02:00:00:00:00:05","—","—","—","—",null,null,null,null,null,false);
        var secondOther=firstOther with {Mac="02:00:00:00:00:06",Ip="192.0.2.16",Name="Второй сосед"};
        var initial=sample with {OwnIp=null,Clients=[firstOnline,secondOnline,firstOffline,secondOffline]};
        Present([firstOther,secondOther],initial,true,"");

        var tables=new[]{Online,Offline,Other};
        if(tables.Any(table=>table.Items.Count!=2))throw new InvalidOperationException("Client refresh fixture");
        var sources=tables.Select(table=>table.ItemsSource).ToArray();
        var firstRows=tables.Select(table=>table.Items[0]).ToArray();
        var secondRows=tables.Select(table=>table.Items[1]).ToArray();
        Online.SelectedValue=firstOnline.Mac;
        if(!ReferenceEquals(Online.SelectedItem,firstRows[0]))throw new InvalidOperationException("Client refresh selection fixture");

        var rateCell=(StackPanel)((DataTemplate)Resources["Rate"]).LoadContent();
        rateCell.DataContext=firstRows[0];
        rateCell.Measure(new Size(170,60));
        rateCell.Arrange(new Rect(0,0,170,60));
        rateCell.UpdateLayout();
        var down=(TextBlock)rateCell.Children[0];
        if(down.Text!="↓  "+ClientDashboardRow.Speed(firstOnline.Rx,Bits))
            throw new InvalidOperationException("Client refresh initial download binding");

        int resets=0, deselections=0;
        void ObserveReset(object? sender,NotifyCollectionChangedEventArgs e)
        {
            if(e.Action==NotifyCollectionChangedAction.Reset)resets++;
        }
        void ObserveSelection(object sender,SelectionChangedEventArgs e)
        {
            if(e.RemovedItems.Contains(firstRows[0]))deselections++;
        }
        foreach(var table in tables)((INotifyCollectionChanged)table.Items).CollectionChanged+=ObserveReset;
        Online.SelectionChanged+=ObserveSelection;
        try
        {
            var faster=firstOnline with {Rx=456};
            var reversed=initial with {Clients=[secondOffline,firstOffline,secondOnline,faster]};
            Present([secondOther,firstOther],reversed,true,"");
            for(int i=0;i<tables.Length;i++)
            {
                if(!ReferenceEquals(tables[i].ItemsSource,sources[i]) || tables[i].Items.Count!=2 ||
                    !ReferenceEquals(tables[i].Items[0],firstRows[i]) || !ReferenceEquals(tables[i].Items[1],secondRows[i]))
                    throw new InvalidOperationException($"Client refresh changed table {tables[i].Name} for reordered input");
            }
            if(down.Text!="↓  "+ClientDashboardRow.Speed(faster.Rx,Bits))
                throw new InvalidOperationException("Client refresh download binding did not update");

            Sort.SelectedIndex=3;
            if(!ReferenceEquals(Online.Items[0],firstRows[0]))
                throw new InvalidOperationException("Client download sort fixture");
            Present([secondOther,firstOther],reversed with {Clients=[secondOffline,firstOffline,secondOnline with {Rx=999},faster]},true,"");
            if(!ReferenceEquals(Online.ItemsSource,sources[0]) || !ReferenceEquals(Online.Items[0],secondRows[0]) ||
                !ReferenceEquals(Online.Items[1],firstRows[0]))
                throw new InvalidOperationException("Client refresh did not reorder download sort in place");

            Present([secondOther,firstOther],reversed with {Clients=[secondOffline,firstOffline,faster]},true,"");
            if(!ReferenceEquals(Online.ItemsSource,sources[0]) || Online.Items.Count!=1 ||
                !ReferenceEquals(Online.Items[0],firstRows[0]))
                throw new InvalidOperationException("Client refresh did not remove the departed client in place");
            var newcomer=secondOnline with {Mac="02:00:00:00:00:07",Name="Новый клиент",Ip="192.0.2.17"};
            Present([secondOther,firstOther],reversed with {Clients=[secondOffline,firstOffline,newcomer,faster]},true,"");
            if(!ReferenceEquals(Online.ItemsSource,sources[0]) || Online.Items.Count!=2 ||
                !ReferenceEquals(Online.Items[0],firstRows[0]) || ReferenceEquals(Online.Items[1],secondRows[0]))
                throw new InvalidOperationException("Client refresh did not insert the new client in place");
            if(resets!=0 || deselections!=0 || !Equals(Online.SelectedValue,firstOnline.Mac))
                throw new InvalidOperationException($"Client refresh selection or table reset ({deselections} deselections, {resets} resets)");
        }
        finally
        {
            foreach(var table in tables)((INotifyCollectionChanged)table.Items).CollectionChanged-=ObserveReset;
            Online.SelectionChanged-=ObserveSelection;
            Sort.SelectedIndex=0;
        }
    }
}

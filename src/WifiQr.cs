// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using ZXing;
using ZXing.QrCode;
namespace FlintBox;
internal sealed class WifiQr:Window
{
    readonly TextBox name=new();
    readonly PasswordBox secret=new();
    readonly ComboBox type=new(){ItemsSource=new[]{"WPA","nopass"},SelectedIndex=0};
    readonly Image qr=new(){Height=270,Stretch=Stretch.Uniform};
    readonly TextBlock message=new(){TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,8)};
    internal WifiQr(string ssid){
        Width=560;Height=690;Title="Wi-Fi · QR и подключение ПК";WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var panel=new StackPanel{Margin=new(18)};Content=new ScrollViewer{Content=panel};
        void Label(string text)=>panel.Children.Add(new TextBlock{Text=text,Margin=new(0,7,0,4)});
        void Button(string text,Action run){var button=new Button{Content=text,Padding=new(9),Margin=new(2)};
            button.Click+=(_,_)=>{try{run();}catch{message.Text="Проверьте параметры сети, файл или доступность адаптера Wi-Fi.";}};panel.Children.Add(button);}
        Label("Имя сети (SSID)");panel.Children.Add(name);name.Text=ssid;
        Label("Защита · WPA2-Personal или открытая сеть");panel.Children.Add(type);
        Label("Пароль · вводится локально");panel.Children.Add(secret);
        name.TextChanged+=(_,_)=>qr.Source=null;secret.PasswordChanged+=(_,_)=>qr.Source=null;
        type.SelectionChanged+=(_,_)=>{qr.Source=null;secret.IsEnabled=type.SelectedIndex==0;};
        Button("Открыть изображение QR",Read);
        Button("Показать QR с данными сети",()=>{Validate();qr.Source=Encode(name.Text,secret.Password,type.SelectedIndex==0);message.Text="Код содержит данные доступа. Не публикуйте его.";});
        Button("Подключить ПК к сети",Connect);
        panel.Children.Add(message);panel.Children.Add(qr);Closed+=(_,_)=>{secret.Clear();qr.Source=null;};
    }
    void Validate(){
        if(Encoding.UTF8.GetByteCount(name.Text) is <1 or >32 || name.Text.Any(char.IsControl) ||
           type.SelectedIndex==0 && (secret.Password.Length is <8 or >63 || secret.Password.Any(char.IsControl)))throw new ArgumentException();
    }
    static string Escape(string value)=>string.Concat(value.Select(c=>"\\;,:\"".Contains(c)?"\\"+c:c.ToString()));
    static BitmapSource Encode(string id,string password,bool secure){
        var writer=new BarcodeWriterPixelData{Format=BarcodeFormat.QR_CODE,Options=new QrCodeEncodingOptions{CharacterSet="UTF-8",Width=480,Height=480,Margin=4}};
        var b=writer.Write($"WIFI:T:{(secure?"WPA":"nopass")};S:{Escape(id)};P:{(secure?Escape(password):"")};;");
        return BitmapSource.Create(b.Width,b.Height,96,96,PixelFormats.Bgra32,null,b.Pixels,b.Width*4);
    }
    internal static string ReadQrText(BitmapSource bitmap){
        if((long)bitmap.PixelWidth*bitmap.PixelHeight>24000000)throw new System.FormatException();
        var img=new FormatConvertedBitmap(bitmap,PixelFormats.Bgra32,null,0);
        byte[] raw=new byte[img.PixelWidth*img.PixelHeight*4];img.CopyPixels(raw,img.PixelWidth*4,0);
        var reader=new BarcodeReaderGeneric{AutoRotate=true};
        reader.Options.PossibleFormats=[BarcodeFormat.QR_CODE];
        var code=reader.Decode(raw,img.PixelWidth,img.PixelHeight,RGBLuminanceSource.BitmapFormat.BGRA32)?.Text;
        return code??throw new System.FormatException();
    }
    static Dictionary<string,string> Decode(BitmapSource bitmap){
        var code=ReadQrText(bitmap);
        if(!code.StartsWith("WIFI:",StringComparison.Ordinal))throw new System.FormatException();
        Dictionary<string,string> fields=new();var part=new StringBuilder();bool escaped=false;
        foreach(char c in code[5..]){
            if(escaped){part.Append(c);escaped=false;continue;}
            if(c=='\\'){escaped=true;continue;}
            if(c!=';'){part.Append(c);continue;}
            var pair=part.ToString().Split(':',2);if(pair.Length==2)fields.Add(pair[0],pair[1]);part.Clear();
        }
        if(!fields.ContainsKey("S")||fields.GetValueOrDefault("T") is not ("WPA" or "nopass"))throw new System.FormatException();
        return fields;
    }
    internal static bool Check(){
        var v=Decode(Encode("Тест;LAN","a:b\\c,123",true));
        return v["S"]=="Тест;LAN"&&v["P"]=="a:b\\c,123"&&Decode(Encode("Open","",false))["T"]=="nopass";
    }
    void Read(){
        var picker=new Microsoft.Win32.OpenFileDialog{Filter="PNG, JPEG, BMP|*.png;*.jpg;*.jpeg;*.bmp"};
        if(picker.ShowDialog(this)!=true)return;
        using var s=picker.OpenFile();if(s.Length>16777216)throw new System.FormatException();
        var d=Decode(BitmapFrame.Create(s,BitmapCreateOptions.IgnoreImageCache,BitmapCacheOption.None));
        name.Text=d["S"];type.SelectedIndex=d["T"]=="WPA"?0:1;secret.Password=d.GetValueOrDefault("P")??"";message.Text="Проверьте SSID перед подключением.";
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct Parameters{
        public int mode;[MarshalAs(UnmanagedType.LPWStr)]public string xml;public IntPtr ssid,bssid;public int bss,flags;
    }
    [DllImport("wlanapi")]static extern uint WlanOpenHandle(int version,IntPtr unused,out int actual,out IntPtr handle);
    [DllImport("wlanapi")]static extern uint WlanEnumInterfaces(IntPtr handle,IntPtr unused,out IntPtr list);
    [DllImport("wlanapi")]static extern uint WlanConnect(IntPtr handle,ref Guid id,ref Parameters profile,IntPtr unused);
    [DllImport("wlanapi")]static extern uint WlanCloseHandle(IntPtr handle,IntPtr unused);
    [DllImport("wlanapi")]static extern void WlanFreeMemory(IntPtr list);
    void Connect(){
        if(LocalObservation.BlockReason() is string block){message.Text=block;return;}
        Validate();
        if(MessageBox.Show(this,$"Подключить ПК к «{name.Text}»? Текущая связь с роутером может прерваться.","Wi-Fi",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        XNamespace ns="http://www.microsoft.com/networking/WLAN/profile/v1";
        XElement E(string key,params object[] args)=>new(ns+key,args);
        bool secure=type.SelectedIndex==0;
        var security=E("security",E("authEncryption",E("authentication",secure?"WPA2PSK":"open"),E("encryption",secure?"AES":"none"),E("useOneX","false")));
        if(secure)security.Add(E("sharedKey",E("keyType","passPhrase"),E("protected","false"),E("keyMaterial",secret.Password)));
        var xml=E("WLANProfile",E("name",name.Text),E("SSIDConfig",E("SSID",E("name",name.Text))),E("connectionType","ESS"),E("connectionMode","manual"),E("MSM",security));
        var options=new Parameters{mode=1,bss=1,xml=xml.ToString(SaveOptions.DisableFormatting)};
        if(WlanOpenHandle(2,IntPtr.Zero,out _,out var h)!=0)throw new InvalidOperationException();
        try{
            if(WlanEnumInterfaces(h,IntPtr.Zero,out var list)!=0)throw new InvalidOperationException();
            try{
                if(Marshal.ReadInt32(list)!=1){message.Text="Для подключения нужен один доступный Wi-Fi адаптер.";return;}
                var id=Marshal.PtrToStructure<Guid>(list+8);
                message.Text=WlanConnect(h,ref id,ref options,IntPtr.Zero)==0?"Запрос передан Windows. Проверьте подключение в параметрах сети.":"Windows отклонила подключение.";
            }finally{WlanFreeMemory(list);}
        }finally{WlanCloseHandle(h,IntPtr.Zero);}
    }
}

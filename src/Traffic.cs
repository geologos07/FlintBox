// SPDX-License-Identifier: MPL-2.0
using System.Windows;
using System.Windows.Media;
using System.Globalization;

namespace FlintBox;
public sealed class Traffic:FrameworkElement
{
    public IReadOnlyList<(double Rx,double Tx)> Samples {get;set;}=[];
    protected override void OnRender(DrawingContext dc)
    {
        double w=ActualWidth,h=ActualHeight;
        if(w<160 || h<30)return;
        var grid=new Pen(new SolidColorBrush(Color.FromRgb(43,58,79)),1);
        var label=new SolidColorBrush(Color.FromRgb(158,175,195));
        void Text(string s,double x,double y)=>dc.DrawText(new FormattedText(s,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,new Typeface("Segoe UI"),11,label,VisualTreeHelper.GetDpi(this).PixelsPerDip),new Point(x,y));
        double max=Samples.Select(s=>Math.Max(s.Rx,s.Tx)).DefaultIfEmpty(0).Max();
        double unit=max>=125000?125000:125;
        double scale=Math.Max(1,Math.Ceiling(max/unit*1.12));
        var height=h-20;
        for(int i=0;i<4;i++)
        {
            double y=8+height*i/3;
            dc.DrawLine(grid,new Point(0,y),new Point(w-92,y));
            Text((scale*(3-i)/3).ToString("0.#")+(unit==125?" Кбит/с":" Мбит/с"),w-84,y-7);
        }
        if(Samples.Count<2){Text("График появится после трёх опросов",12,h/2-9);return;}
        void Draw(bool download, Color color)
        {
            var line=new StreamGeometry();
            var fill=new StreamGeometry();
            using(var a=line.Open())
            using(var b=fill.Open())
            {
                b.BeginFigure(new Point(0,height+8),true,true);
                for(int i=0;i<Samples.Count;i++){
                    var v=download?Samples[i].Rx:Samples[i].Tx;
                    var point=new Point((w-92)*i/(Samples.Count-1),8+height*(1-v/unit/scale));
                    if(i==0)a.BeginFigure(point,false,false);else a.LineTo(point,true,false);
                    b.LineTo(point,true,false);
                }
                b.LineTo(new Point(w-92,height+8),true,false);
            }
            dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(48,color.R,color.G,color.B),Color.FromArgb(0,color.R,color.G,color.B),90),null,fill);
            dc.DrawGeometry(null,new Pen(new SolidColorBrush(color),2){LineJoin=PenLineJoin.Round},line);
        }
        Draw(true,Color.FromRgb(86,226,194));
        Draw(false,Color.FromRgb(124,169,255));
    }
}

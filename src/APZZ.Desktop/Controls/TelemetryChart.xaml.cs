using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace APZZ.Desktop.Controls;

public partial class TelemetryChart : UserControl
{
    public static readonly DependencyProperty ChartTitleProperty =
        DependencyProperty.Register(nameof(ChartTitle), typeof(string), typeof(TelemetryChart), new PropertyMetadata("TELEMETRY"));

    public static readonly DependencyProperty ChartSubtitleProperty =
        DependencyProperty.Register(nameof(ChartSubtitle), typeof(string), typeof(TelemetryChart), new PropertyMetadata("Rolling real-time samples"));

    public static readonly DependencyProperty CurrentValueLabelProperty =
        DependencyProperty.Register(nameof(CurrentValueLabel), typeof(string), typeof(TelemetryChart), new PropertyMetadata("0%"));

    public static readonly DependencyProperty SamplesProperty =
        DependencyProperty.Register(nameof(Samples), typeof(IEnumerable<double>), typeof(TelemetryChart),
            new PropertyMetadata(null, OnSamplesChanged));

    private INotifyCollectionChanged? _subscribedCollection;

    public TelemetryChart()
    {
        InitializeComponent();
    }

    public string ChartTitle
    {
        get => (string)GetValue(ChartTitleProperty);
        set => SetValue(ChartTitleProperty, value);
    }

    public string ChartSubtitle
    {
        get => (string)GetValue(ChartSubtitleProperty);
        set => SetValue(ChartSubtitleProperty, value);
    }

    public string CurrentValueLabel
    {
        get => (string)GetValue(CurrentValueLabelProperty);
        set => SetValue(CurrentValueLabelProperty, value);
    }

    public IEnumerable<double>? Samples
    {
        get => (IEnumerable<double>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    private static void OnSamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TelemetryChart chart) return;

        if (chart._subscribedCollection is not null)
        {
            chart._subscribedCollection.CollectionChanged -= chart.Samples_CollectionChanged;
            chart._subscribedCollection = null;
        }

        if (e.NewValue is INotifyCollectionChanged observable)
        {
            chart._subscribedCollection = observable;
            observable.CollectionChanged += chart.Samples_CollectionChanged;
        }

        chart.RenderChart();
    }

    private void Samples_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RenderChart();
    }

    private void PlotCanvas_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderChart();
    }

    private void RenderChart()
    {
        var width = PlotCanvas.ActualWidth;
        var height = PlotCanvas.ActualHeight;
        if (width <= 4 || height <= 4 || Samples is null)
        {
            LineSeries.Points.Clear();
            AreaPolygon.Points.Clear();
            return;
        }

        var values = Samples.ToList();
        if (values.Count == 0)
        {
            LineSeries.Points.Clear();
            AreaPolygon.Points.Clear();
            return;
        }

        if (values.Count == 1)
        {
            values.Insert(0, values[0]);
        }

        var linePoints = new PointCollection(values.Count);
        var areaPoints = new PointCollection(values.Count + 2);

        double stepX = width / Math.Max(1, values.Count - 1);
        for (int i = 0; i < values.Count; i++)
        {
            double clamped = Math.Clamp(values[i], 0, 100);
            double x = i * stepX;
            double y = height - (clamped / 100.0) * (height - 8) - 4;
            linePoints.Add(new Point(x, y));
            areaPoints.Add(new Point(x, y));
        }

        areaPoints.Add(new Point((values.Count - 1) * stepX, height));
        areaPoints.Add(new Point(0, height));

        LineSeries.Points = linePoints;
        AreaPolygon.Points = areaPoints;
    }
}

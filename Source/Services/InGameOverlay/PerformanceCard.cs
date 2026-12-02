using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AnikiHelper.Services.InGameOverlay
{
    /// <summary>
    /// Small CPU / GPU card for the overlay menu: temperature, usage % and a green usage graph
    /// of the last ~40 seconds. Only samples while the overlay is open.
    /// </summary>
    internal sealed class PerformanceCard : Border
    {
        private const int HistoryLength = 40;
        private const double GraphWidth = 170;
        private const double GraphHeight = 34;
        private static readonly Color Green = Color.FromRgb(0x34, 0xC7, 0x59);

        private readonly HardwareMonitor monitor;
        private readonly Row cpuRow;
        private readonly Row gpuRow;

        private sealed class Row
        {
            public TextBlock Temp;
            public TextBlock Usage;
            public Polyline Line;
            public Polygon Fill;
            public readonly List<double> History = new List<double>();
        }

        public PerformanceCard()
        {
            CornerRadius = new CornerRadius(12);
            Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            BorderThickness = new Thickness(1);
            Padding = new Thickness(16, 12, 16, 12);
            IsHitTestVisible = false;
            Focusable = false;

            var stack = new StackPanel();
            var header = new TextBlock
            {
                Text = "PERFORMANCE",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Opacity = 0.6,
                Margin = new Thickness(0, 0, 0, 6),
                Foreground = Brushes.White
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            stack.Children.Add(header);

            cpuRow = BuildRow(stack, "CPU");
            gpuRow = BuildRow(stack, "GPU");
            Child = stack;

            monitor = new HardwareMonitor(LogManager.GetLogger());
            monitor.Sampled += sample =>
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() => Apply(sample)), DispatcherPriority.Background);
                }
                catch
                {
                }
            };
        }

        public void Start()
        {
            monitor.Start();
        }

        public void Stop()
        {
            monitor.Stop();
        }

        private static Row BuildRow(StackPanel parent, string label)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GraphWidth + 12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var name = new TextBlock
            {
                Text = label,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.White
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            grid.Children.Add(name);

            var graph = new Canvas
            {
                Width = GraphWidth,
                Height = GraphHeight,
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            graph.Children.Add(new Border
            {
                Width = GraphWidth,
                Height = GraphHeight,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0))
            });

            var fill = new Polygon
            {
                Fill = new LinearGradientBrush(
                    Color.FromArgb(0x70, Green.R, Green.G, Green.B),
                    Color.FromArgb(0x08, Green.R, Green.G, Green.B),
                    90)
            };
            var line = new Polyline
            {
                Stroke = new SolidColorBrush(Green),
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round
            };
            graph.Children.Add(fill);
            graph.Children.Add(line);
            Grid.SetColumn(graph, 1);
            grid.Children.Add(graph);

            var temp = new TextBlock
            {
                Text = "--°",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.White
            };
            Grid.SetColumn(temp, 2);
            grid.Children.Add(temp);

            var usage = new TextBlock
            {
                Text = "--%",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Green)
            };
            Grid.SetColumn(usage, 3);
            grid.Children.Add(usage);

            parent.Children.Add(grid);
            return new Row { Temp = temp, Usage = usage, Line = line, Fill = fill };
        }

        private void Apply(HardwareSample sample)
        {
            ApplyRow(cpuRow, sample.CpuUsage, sample.CpuTemp);
            ApplyRow(gpuRow, sample.GpuUsage, sample.GpuTemp);
        }

        private static void ApplyRow(Row row, double? usage, double? temp)
        {
            row.Usage.Text = usage.HasValue ? Math.Round(usage.Value) + "%" : "--%";
            row.Temp.Text = temp.HasValue ? Math.Round(temp.Value) + "°C" : "--°";
            row.Temp.Foreground = new SolidColorBrush(TempColor(temp));

            row.History.Add(usage ?? 0);
            while (row.History.Count > HistoryLength)
            {
                row.History.RemoveAt(0);
            }

            // Newest on the right; the line fills in from the right as samples arrive.
            var step = GraphWidth / (HistoryLength - 1);
            var offset = (HistoryLength - row.History.Count) * step;
            var points = new PointCollection(row.History.Count + 2);
            var line = new PointCollection(row.History.Count);
            for (var i = 0; i < row.History.Count; i++)
            {
                var x = offset + i * step;
                var y = GraphHeight - 2 - (row.History[i] / 100.0) * (GraphHeight - 4);
                line.Add(new Point(x, y));
            }

            if (line.Count > 0)
            {
                points.Add(new Point(line[0].X, GraphHeight));
                foreach (var p in line)
                {
                    points.Add(p);
                }

                points.Add(new Point(line[line.Count - 1].X, GraphHeight));
            }

            row.Line.Points = line;
            row.Fill.Points = points;
        }

        private static Color TempColor(double? temp)
        {
            if (!temp.HasValue)
            {
                return Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
            }

            if (temp.Value >= 85)
            {
                return Color.FromRgb(0xFF, 0x5A, 0x5A);
            }

            return temp.Value >= 72 ? Color.FromRgb(0xFF, 0xC8, 0x4A) : Colors.White;
        }
    }
}

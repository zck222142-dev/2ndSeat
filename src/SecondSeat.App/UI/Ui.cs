using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace SecondSeat.UI
{
    /// <summary>Small UI kit so every page looks the same (dark, teal accent: HaulDeck's look in a different colour).</summary>
    public static class Ui
    {
        public static readonly SolidColorBrush Bg = Hex("#12100E");
        public static readonly SolidColorBrush Panel = Hex("#1C1916");
        public static readonly SolidColorBrush PanelHover = Hex("#25211D");
        public static readonly SolidColorBrush Line = Hex("#2E2924");
        public static readonly SolidColorBrush Text = Hex("#ECE6DC");
        public static readonly SolidColorBrush Muted = Hex("#A39A8C");
        public static readonly SolidColorBrush Accent = Hex("#3FC1C9");
        public static readonly SolidColorBrush AccentDark = Hex("#04181A");
        public static readonly SolidColorBrush Green = Hex("#4CAF6A");
        public static readonly SolidColorBrush Red = Hex("#D9534F");

        public static readonly FontFamily Font = new FontFamily("Segoe UI");

        private static SolidColorBrush Hex(string hex)
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            b.Freeze();
            return b;
        }

        // ---------------- text ----------------

        public static TextBlock Title(string text) => new TextBlock
        {
            Text = text, FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = Text,
            Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap,
        };

        public static TextBlock Subtitle(string text) => new TextBlock
        {
            Text = text, FontSize = 16, Foreground = Muted, Margin = new Thickness(0, 0, 0, 24),
            TextWrapping = TextWrapping.Wrap,
        };

        public static TextBlock Heading(string text) => new TextBlock
        {
            Text = text, FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Text,
            Margin = new Thickness(0, 16, 0, 8),
        };

        public static TextBlock Body(string text, Brush color = null) => new TextBlock
        {
            Text = text, FontSize = 14, Foreground = color ?? Muted, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };

        // ---------------- buttons ----------------

        private static ControlTemplate _flat;
        private static ControlTemplate FlatTemplate
        {
            get
            {
                if (_flat != null) return _flat;
                var border = new FrameworkElementFactory(typeof(Border));
                border.SetBinding(Border.BackgroundProperty, Bind("Background"));
                border.SetBinding(Border.BorderBrushProperty, Bind("BorderBrush"));
                border.SetBinding(Border.BorderThicknessProperty, Bind("BorderThickness"));
                border.SetBinding(Border.PaddingProperty, Bind("Padding"));
                border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
                var content = new FrameworkElementFactory(typeof(ContentPresenter));
                content.SetBinding(ContentPresenter.HorizontalAlignmentProperty, Bind("HorizontalContentAlignment"));
                content.SetBinding(ContentPresenter.VerticalAlignmentProperty, Bind("VerticalContentAlignment"));
                border.AppendChild(content);
                _flat = new ControlTemplate(typeof(Button)) { VisualTree = border };
                return _flat;
            }
        }

        private static Binding Bind(string path) =>
            new Binding(path) { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) };

        private static Button BaseButton(object content, Action onClick, Brush bg, Brush fg, Brush border)
        {
            var b = new Button
            {
                Content = content, Template = FlatTemplate, Background = bg, Foreground = fg,
                BorderBrush = border, BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
                Padding = new Thickness(20, 12, 20, 12), FontSize = 15, FontWeight = FontWeights.SemiBold,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                FocusVisualStyle = null,
            };
            b.Click += (_, __) => onClick?.Invoke();
            b.IsEnabledChanged += (_, __) => b.Opacity = b.IsEnabled ? 1.0 : 0.45;
            return b;
        }

        public static Button Primary(string text, Action onClick)
        {
            var b = BaseButton(text, onClick, Accent, AccentDark, Accent);
            b.MouseEnter += (_, __) => b.Opacity = 0.9;
            b.MouseLeave += (_, __) => b.Opacity = b.IsEnabled ? 1.0 : 0.45;
            return b;
        }

        public static Button Secondary(string text, Action onClick)
        {
            var b = BaseButton(text, onClick, Brushes.Transparent, Text, Line);
            b.MouseEnter += (_, __) => b.BorderBrush = Muted;
            b.MouseLeave += (_, __) => b.BorderBrush = Line;
            return b;
        }

        /// <summary>Big card-style choice button with a title and a description.</summary>
        public static Button Choice(string title, string description, Action onClick, string tag = null)
        {
            var stack = new StackPanel();
            var top = new StackPanel { Orientation = Orientation.Horizontal };
            top.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Text });
            if (!string.IsNullOrEmpty(tag))
            {
                top.Children.Add(new Border
                {
                    Margin = new Thickness(10, 2, 0, 0), Padding = new Thickness(8, 1, 8, 1), CornerRadius = new CornerRadius(8),
                    BorderBrush = Accent, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = tag, FontSize = 11, Foreground = Accent },
                });
            }
            stack.Children.Add(top);
            stack.Children.Add(new TextBlock
            {
                Text = description, FontSize = 14, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });

            var b = BaseButton(stack, onClick, Panel, Text, Line);
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            b.Padding = new Thickness(20, 16, 20, 16);
            b.Margin = new Thickness(0, 0, 0, 12);
            b.FontWeight = FontWeights.Normal;
            b.MouseEnter += (_, __) => { b.Background = PanelHover; b.BorderBrush = Accent; };
            b.MouseLeave += (_, __) => { b.Background = Panel; b.BorderBrush = Line; };
            return b;
        }

        // ---------------- layout ----------------

        public static StackPanel Stack(params UIElement[] children)
        {
            var s = new StackPanel();
            foreach (var c in children) if (c != null) s.Children.Add(c);
            return s;
        }

        public static StackPanel Row(params UIElement[] children)
        {
            var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
            foreach (var c in children)
            {
                if (c == null) continue;
                if (c is FrameworkElement fe && s.Children.Count > 0) fe.Margin = new Thickness(10, fe.Margin.Top, fe.Margin.Right, fe.Margin.Bottom);
                s.Children.Add(c);
            }
            return s;
        }

        public static Border Card(UIElement child, Thickness? margin = null) => new Border
        {
            Background = Panel, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20), Margin = margin ?? new Thickness(0, 0, 0, 12), Child = child,
        };

        /// <summary>A coloured dot + label, e.g. "● Game connected".</summary>
        public static StackPanel Status(out TextBlock label, out System.Windows.Shapes.Ellipse dot, string text = "")
        {
            dot = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = Muted, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            label = new TextBlock { Text = text, FontSize = 15, Foreground = Text, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(dot);
            row.Children.Add(label);
            return row;
        }

        public static TextBox Input(string text = "", double width = 260) => new TextBox
        {
            Text = text, Width = width, FontSize = 15, Padding = new Thickness(10, 8, 10, 8), Background = Panel,
            Foreground = Text, BorderBrush = Line, CaretBrush = Text, HorizontalAlignment = HorizontalAlignment.Left,
        };

        public static CheckBox Check(string text, bool isChecked) => new CheckBox
        {
            Content = new TextBlock { Text = text, Foreground = Text, FontSize = 14 }, IsChecked = isChecked,
            Margin = new Thickness(0, 4, 0, 4), VerticalContentAlignment = VerticalAlignment.Center,
        };
    }
}

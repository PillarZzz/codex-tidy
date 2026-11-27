using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CodexTidy
{
    internal static class UI
    {
        public const string Ink = "InkPrimary", Muted = "InkMuted", Accent = "AccentText", Line = "BorderSubtle";

        public static Border Surface(this Border border, string key)
        {
            border.SetResourceReference(Border.BackgroundProperty, key);
            return border;
        }

        private static readonly Dictionary<string, string> icons = new Dictionary<string, string>
        {
            {
                "home",
                "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z"
            },
            {
                "files",
                "M2,7 Q2,5 4,5 H9 L11,8 H20 Q22,8 22,10 V18 Q22,20 20,20 H4 Q2,20 2,18 Z"
            },
            {
                "sessions",
                "M3,5 Q3,3 5,3 H16 Q18,3 18,5 V13 Q18,15 16,15 H9 L5,19 V15 H5 Q3,15 3,13 Z M20,8 H21 V18 H17 L17,21 L13,18"
            },
            {
                "advice",
                "M12,2 L14.5,9.5 L22,12 L14.5,14.5 L12,22 L9.5,14.5 L2,12 L9.5,9.5 Z"
            },
            {
                "vault",
                "M3,8 H21 V20 H3 Z M2,4 H22 V8 H2 Z M9,12 H15"
            },
            {
                "scope",
                "M3,6 H8 M12,6 H21 M3,12 H14 M18,12 H21 M3,18 H6 M10,18 H21 M8,3 V9 M15,9 V15 M7,15 V21"
            },
            {
                "disk",
                "M5,4 H19 L22,14 V19 Q22,20 20,20 H4 Q2,20 2,18 V14 Z M3,14 H21 M16,17 H19"
            },
            {
                "scan",
                "M20,10 A8,8 0 0 0 6,6 L3,9 M3,4 V9 H8 M4,14 A8,8 0 0 0 18,18 L21,15 M21,20 V15 H16"
            },
            {
                "arrow",
                "M4,12 H20 M14,6 L20,12 L14,18"
            },
            {
                "chevron",
                "M9,5 L16,12 L9,19"
            },
            {
                "file",
                "M5,2 H14 L20,8 V22 H5 Z M14,2 V8 H20 M8,13 H16 M8,17 H14"
            },
            {
                "clock",
                "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 M12,6 V12 L16,14"
            },
            {
                "keep",
                "M6,3 H18 V21 L12,17 L6,21 Z"
            },
            {
                "cache",
                "M13,2 L5,13 H11 L10,22 L19,10 H13 Z"
            },
            {
                "box",
                "M2,7 L12,2 L22,7 L12,12 Z M3,8 V17 L12,22 L21,17 V8 M12,12 V22"
            },
            {
                "shield",
                "M12,2 L20,5 V12 Q19,18 12,22 Q5,18 4,12 V5 Z M8,12 L11,15 L16,9"
            },
            {
                "image",
                "M3,4 H21 V20 H3 Z M4,17 L9,12 L13,16 L16,13 L21,18 M15,9 A1.5,1.5 0 1 1 18,9 A1.5,1.5 0 1 1 15,9"
            },
            {
                "search",
                "M16,10 A6,6 0 1 1 4,10 A6,6 0 1 1 16,10 M15,15 L21,21"
            },
            {
                "check",
                "M4,12 L9,17 L20,6"
            },
            {
                "back",
                "M20,12 H4 M10,6 L4,12 L10,18"
            },
            {
                "info",
                "M21,12 A9,9 0 1 1 3,12 A9,9 0 1 1 21,12 M12,11 V17 M12,7 V8"
            }
        };
        public static FrameworkElement Icon(string key, double size, string color)
        {
            var p = new Path
            {
                Data = Geometry.Parse(icons[key]),
                StrokeThickness = 1.65,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            p.SetResourceReference(Path.StrokeProperty, color);
            var c = new Canvas
            {
                Width = 24,
                Height = 24
            };
            c.Children.Add(p);
            return new Viewbox
            {
                Child = c,
                Width = size,
                Height = size,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        public static TextBlock Text(string s, double size = 13, string color = Ink, bool bold = false)
        {
            var t = new TextBlock
            {
                Text = s,
                FontSize = size,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            t.SetResourceReference(TextBlock.ForegroundProperty, color);
            return t;
        }

        public static TextBlock Wrap(string s, double size = 13, string color = Muted)
        {
            var t = Text(s, size, color);
            t.TextWrapping = TextWrapping.Wrap;
            t.TextTrimming = TextTrimming.None;
            return t;
        }

        public static StackPanel Inline(params UIElement[] children)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            foreach (var child in children)
                panel.Children.Add(child);
            return panel;
        }

        public static TextBlock Caption(string text, double size = 13, string color = Ink)
        {
            var t = Text(text, size, color);
            t.Margin = new Thickness(8, 0, 0, 0);
            return t;
        }

        public static Button Button(Window w, string name, Action click, string style = null, string icon = null)
        {
            var b = new Button
            {
                Content = name,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (style != null)
                b.Style = (Style)w.FindResource(style);
            if (icon != null)
                b.Content = Inline(Icon(icon, 15, style == "Primary" ? "OnAccent" : Accent), Caption(name, 13, style == "Primary" ? "OnAccent" : Ink));
            AutomationProperties.SetName(b, name);
            b.Click += delegate
            {
                click();
            };
            return b;
        }

        public static Border Card(UIElement child, double pad = 20, string background = "BgCard")
        {
            var card = new Border
            {
                Child = child,
                Padding = new Thickness(pad),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13)
            };
            card.SetResourceReference(Border.BorderBrushProperty, Line);
            return card.Surface(background);
        }

        public static Border Tile(string key, string bg, string ink, double size = 32)
        {
            return new Border
            {
                Child = Icon(key, size * .54, ink),
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size * .27),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            }.Surface(bg);
        }

        public static Grid Columns(params double[] weights)
        {
            var g = new Grid();
            foreach (var w in weights)
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = w == 0 ? GridLength.Auto : w < 0 ? new GridLength(-w) : new GridLength(w, GridUnitType.Star) });
            return g;
        }

        public static Grid Rows(params bool[] stretch)
        {
            var g = new Grid();
            foreach (bool star in stretch)
                g.RowDefinitions.Add(new RowDefinition { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            return g;
        }

        public static void Put(Grid g, UIElement child, int col = 0, int row = 0)
        {
            Grid.SetColumn(child, col);
            Grid.SetRow(child, row);
            g.Children.Add(child);
        }

        public static Border Rule()
        {
            return new Border
            {
                Height = 1,
                Margin = new Thickness(0, 10, 0, 10)
            }.Surface(Line);
        }

        public static ScrollViewer Scroll(UIElement child)
        {
            return new ScrollViewer
            {
                Content = child,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
        }

        public static Button Row(Window w, UIElement content, string label, Action click)
        {
            var b = Button(w, label, click, "Quiet");
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            b.Content = content;
            b.Padding = new Thickness(3, 6, 3, 6);
            return b;
        }

        public static string KindIcon(Kind k)
        {
            return new[]
            {
                "sessions",
                "image",
                "cache",
                "file",
                "box",
                "shield"
            }[(int)k];
        }
    }
}

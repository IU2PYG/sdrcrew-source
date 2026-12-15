using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Controls
{
    // The author and the alpha testers as one table: role | callsign | - | name. Every cell uses the same font size and line height, so the
    // columns line up exactly and so do the baselines across a row. Used by the splash screen and the Credits tab.
    public static class PeopleGrid
    {
        public static Grid Build(Brush roleBrush, Brush valueBrush, double fontSize = 15, double lineHeight = 24, HorizontalAlignment align = HorizontalAlignment.Left)
        {
            var g = new Grid { HorizontalAlignment = align };
            for (var c = 0; c < 4; c++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var rows = new List<(string Role, string Callsign, string Name)>();
            rows.Add((AppInfo.AuthorLabel + ":", AppInfo.AuthorCallsign, AppInfo.AuthorName));
            for (var i = 0; i < AppInfo.AlphaTesters.Length; i++)
                rows.Add((i == 0 ? AppInfo.AlphaTesterLabel + ":" : "", AppInfo.AlphaTesters[i].Callsign, AppInfo.AlphaTesters[i].Name));

            for (var r = 0; r < rows.Count; r++)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                void Cell(int col, string text, Brush brush, FontWeight weight, Thickness margin)
                {
                    var t = new TextBlock
                    {
                        Text = text, FontSize = fontSize, FontWeight = weight, Foreground = brush, Margin = margin,
                        LineHeight = lineHeight, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, VerticalAlignment = VerticalAlignment.Top,
                    };
                    Grid.SetRow(t, r); Grid.SetColumn(t, col); g.Children.Add(t);
                }
                Cell(0, rows[r].Role, roleBrush, FontWeights.Normal, new Thickness(0, 0, 16, 0));
                Cell(1, rows[r].Callsign, valueBrush, FontWeights.SemiBold, new Thickness(0));
                Cell(2, "-", roleBrush, FontWeights.Normal, new Thickness(10, 0, 10, 0));
                Cell(3, rows[r].Name, valueBrush, FontWeights.SemiBold, new Thickness(0));
            }
            return g;
        }
    }
}

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Tkmm.Core.Services;
using TkSharp.Core.Models;

namespace Tkmm.Converters;

public static class OptionGroupConverters
{
    public static readonly IValueConverter TypeLabel = new GroupTypeLabelConverter();

    public static readonly IValueConverter ShowBulkActions = new GroupShowBulkActionsConverter();

    public static readonly IValueConverter GroupHeaderTooltip = new GroupHeaderTooltipConverter();

    public static readonly IValueConverter OptionRowTooltip = new OptionRowTooltipConverter();

    private sealed class GroupTypeLabelConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return value is OptionGroupType type
                ? type switch {
                    OptionGroupType.Multi => string.Empty,
                    OptionGroupType.MultiRequired => " (pick 1+)",
                    OptionGroupType.Single => " (pick 1)",
                    OptionGroupType.SingleRequired => " (pick 1)",
                    _ => string.Empty
                }
                : string.Empty;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class GroupShowBulkActionsConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return value is TkModOptionGroup group
                && group.Type is OptionGroupType.Multi or OptionGroupType.MultiRequired
                && group.Options.Count >= 2;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class GroupHeaderTooltipConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not TkModOptionGroup { Thumbnail.Bitmap: IImage bitmap }) {
                return null;
            }

            return new Border {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(5),
                ClipToBounds = true,
                Child = new Image { Source = bitmap }
            };
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    private sealed class OptionRowTooltipConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not TkModOption opt) {
                return null;
            }

            var cleanDesc = ModWarningService.StripWarningAndSourceBoilerplate(opt.Description);
            var bitmap = opt.Thumbnail?.Bitmap as IImage;

            if (cleanDesc is null && bitmap is null) {
                return null;
            }

            if (bitmap is null) {
                return new TextBlock {
                    Text = cleanDesc,
                    MaxWidth = 360,
                    TextWrapping = TextWrapping.WrapWithOverflow
                };
            }

            StackPanel panel = new();
            if (cleanDesc is not null) {
                panel.Children.Add(new TextBlock {
                    Margin = new Thickness(0, 0, 0, 5),
                    MaxWidth = 360,
                    Text = cleanDesc,
                    TextWrapping = TextWrapping.WrapWithOverflow
                });
            }

            panel.Children.Add(new Border {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(5),
                ClipToBounds = true,
                Child = new Image { Source = bitmap }
            });

            return panel;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}

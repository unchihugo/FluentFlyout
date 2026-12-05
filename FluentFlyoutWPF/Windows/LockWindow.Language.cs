// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using System.Globalization;
using System.Windows;

namespace FluentFlyoutWPF.Windows;

public partial class LockWindow
{
    public void ShowLanguageFlyout(IntPtr hkl)
    {
        CultureInfo culture;
        try
        {
            // the low word of the keyboard layout handle is the input language identifier
            culture = new CultureInfo((int)((long)hkl & 0xFFFF));
        }
        catch (CultureNotFoundException)
        {
            return;
        }

        if (!SettingsManager.Current.LanguageFlyoutShowRegion && !culture.IsNeutralCulture)
            culture = culture.Parent;

        string name = culture.NativeName;
        if (name.Length > 0) name = char.ToUpper(name[0], culture) + name[1..];

        LangShortText.Text = culture.TwoLetterISOLanguageName.ToUpperInvariant();
        LangFullText.Text = name;

        LockKeysContent.Visibility = Visibility.Collapsed;
        LanguageContent.Visibility = Visibility.Visible;

        // fit the window to the language name, but not smaller than the lock keys flyout
        LanguageContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Width = Math.Max(160, LanguageContent.DesiredSize.Width + 32);

        LockIndicatorRectangle.BeginAnimation(OpacityProperty, null);
        LockIndicatorRectangle.BeginAnimation(WidthProperty, null);
        LockIndicatorRectangle.Opacity = 1.0;
        LockIndicatorRectangle.Width = 60.0;

        ShowFlyout();
    }
}
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HS_Reconnector.Core;
using Localization = HS_Reconnector.Core.Localization;

namespace HS_Reconnector.UI
{
    internal sealed class DonateWindow : Window
    {
        internal const string GitHubRepo = VersionChecker.DefaultRepository;
        internal const string GitHubUrl = "https://github.com/" + VersionChecker.DefaultRepository;
        internal const string BoostyUrl = "https://boosty.to/numbereleven";
        internal const string BoostyDisplay = "boosty.to/numbereleven";
        internal const string TonWalletAddress = "UQCPR4mSZ_FgQ54Ng-0pHg8ZuBA3OtPQFccw9CKCyFGWBPFU";

        private static readonly Brush WindowBg = Freeze(Color.FromRgb(0x12, 0x16, 0x1C));
        private static readonly Brush CardBg = Freeze(Color.FromRgb(0x1A, 0x20, 0x29));
        private static readonly Brush CardBorder = Freeze(Color.FromRgb(0x28, 0x32, 0x40));
        private static readonly Brush ControlBg = Freeze(Color.FromRgb(0x14, 0x19, 0x21));
        private static readonly Brush ControlBorder = Freeze(Color.FromRgb(0x34, 0x41, 0x52));
        private static readonly Brush PrimaryText = Freeze(Color.FromRgb(0xEC, 0xF1, 0xF8));
        private static readonly Brush MutedText = Freeze(Color.FromRgb(0x93, 0xA0, 0xB2));
        private static readonly Brush AccentBrush = Freeze(Color.FromRgb(0x4C, 0xC2, 0xFF));
        private static readonly Brush GoldAccent = Freeze(Color.FromRgb(0xFF, 0xC2, 0x3A));

        private readonly DispatcherTimer copyResetTimer;
        private readonly Button copyButton;

        public DonateWindow(Window owner)
        {
            var canOwn = owner != null && owner.IsVisible;
            if (canOwn)
                Owner = owner;
            Title = Localization.Get("DonateTitle");
            Width = 520;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = canOwn ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            ShowInTaskbar = false;
            Background = WindowBg;
            Foreground = PrimaryText;
            FontFamily = new FontFamily("Segoe UI");

            if (owner?.Icon != null)
                Icon = owner.Icon;

            copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            copyResetTimer.Tick += (s, e) =>
            {
                copyResetTimer.Stop();
                if (copyButton != null)
                    copyButton.Content = Localization.Get("DonateCopy");
            };
            Closed += (s, e) => copyResetTimer.Stop();

            var secondaryStyle = owner?.TryFindResource("SecondaryButton") as Style;
            var primaryStyle = owner?.TryFindResource("PrimaryButton") as Style;

            var root = new StackPanel { Margin = new Thickness(18) };

            var header = new TextBlock
            {
                Text = Localization.Get("DonateHeader"),
                FontSize = 16,
                FontWeight = FontWeights.Bold,
                Foreground = GoldAccent,
                Margin = new Thickness(0, 0, 0, 6)
            };
            root.Children.Add(header);

            var intro = new TextBlock
            {
                Text = Localization.Get("DonateIntro"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = MutedText,
                FontSize = 12.5,
                Margin = new Thickness(0, 0, 0, 14)
            };
            root.Children.Add(intro);

            // Boosty card
            var boostyCard = CreateCard();
            var boostyGrid = new Grid();
            boostyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            boostyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var boostyInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            boostyInfo.Children.Add(new TextBlock
            {
                Text = "Boosty",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = PrimaryText
            });

            var boostyLinkText = new TextBlock { FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
            var boostyLink = new Hyperlink(new Run(BoostyDisplay)) { Foreground = AccentBrush };
            boostyLink.Click += (s, e) => OpenExternalUrl(BoostyUrl);
            boostyLinkText.Inlines.Add(boostyLink);
            boostyInfo.Children.Add(boostyLinkText);
            Grid.SetColumn(boostyInfo, 0);
            boostyGrid.Children.Add(boostyInfo);

            var boostyButton = new Button
            {
                Content = Localization.Get("DonateOpenBoosty"),
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(14, 7, 14, 7)
            };
            if (primaryStyle != null)
                boostyButton.Style = primaryStyle;
            boostyButton.Click += (s, e) => OpenExternalUrl(BoostyUrl);
            Grid.SetColumn(boostyButton, 1);
            boostyGrid.Children.Add(boostyButton);

            boostyCard.Child = boostyGrid;
            root.Children.Add(boostyCard);

            // Telegram Wallet (TON USDT) card
            var tonCard = CreateCard();
            var tonStack = new StackPanel();
            tonStack.Children.Add(new TextBlock
            {
                Text = "Telegram Wallet",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = PrimaryText
            });
            tonStack.Children.Add(new TextBlock
            {
                Text = Localization.Get("DonateTonSubtitle"),
                FontSize = 12,
                Foreground = MutedText,
                Margin = new Thickness(0, 2, 0, 12)
            });

            var qrImage = TryLoadTonQrImage();
            if (qrImage != null)
            {
                var qrFrame = new Border
                {
                    Background = Brushes.White,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 12),
                    Child = new Image
                    {
                        Source = qrImage,
                        Width = 180,
                        Height = 180,
                        Stretch = Stretch.Uniform
                    }
                };
                RenderOptions.SetBitmapScalingMode(qrFrame.Child, BitmapScalingMode.HighQuality);
                tonStack.Children.Add(qrFrame);
            }

            var walletGrid = new Grid();
            walletGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            walletGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var addressBox = new TextBox
            {
                Text = TonWalletAddress,
                IsReadOnly = true,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                Background = ControlBg,
                Foreground = PrimaryText,
                BorderBrush = ControlBorder,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            addressBox.GotKeyboardFocus += (s, e) => addressBox.SelectAll();
            addressBox.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (!addressBox.IsKeyboardFocusWithin)
                {
                    e.Handled = true;
                    addressBox.Focus();
                }
            };
            Grid.SetColumn(addressBox, 0);
            walletGrid.Children.Add(addressBox);

            copyButton = new Button
            {
                Content = Localization.Get("DonateCopy"),
                MinWidth = 96,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (secondaryStyle != null)
                copyButton.Style = secondaryStyle;
            copyButton.Click += CopyAddress_Click;
            Grid.SetColumn(copyButton, 1);
            walletGrid.Children.Add(copyButton);

            tonStack.Children.Add(walletGrid);
            tonCard.Child = tonStack;
            root.Children.Add(tonCard);

            // Footer
            var footer = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
            var closeButton = new Button
            {
                Content = Localization.Get("BtnClose"),
                IsCancel = true,
                MinWidth = 88
            };
            if (secondaryStyle != null)
                closeButton.Style = secondaryStyle;
            closeButton.Click += (s, e) => Close();
            DockPanel.SetDock(closeButton, Dock.Right);
            footer.Children.Add(closeButton);

            var thanks = new TextBlock
            {
                Text = Localization.Get("DonateThanks"),
                Foreground = MutedText,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            footer.Children.Add(thanks);
            root.Children.Add(footer);

            Content = root;
        }

        private void CopyAddress_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(TonWalletAddress);
                copyButton.Content = Localization.Get("DonateCopied");
                copyResetTimer.Stop();
                copyResetTimer.Start();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Could not copy TON address to clipboard: " + ex.Message);
            }
        }

        internal static void OpenExternalUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Could not open link (" + ex.GetType().Name + "): " + ex.Message);
            }
        }

        private static BitmapImage TryLoadTonQrImage()
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri("pack://application:,,,/Assets/ton-qr.png", UriKind.Absolute);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Could not load embedded TON QR image: " + ex.Message);
                return null;
            }
        }

        private static Border CreateCard()
        {
            return new Border
            {
                Background = CardBg,
                BorderBrush = CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12)
            };
        }

        private static Brush Freeze(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}

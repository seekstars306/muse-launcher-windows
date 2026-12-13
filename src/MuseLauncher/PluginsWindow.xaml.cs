using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class PluginsWindow : Window
{
    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };
    private static readonly ConcurrentDictionary<string, BitmapImage> ThumbMemoryCache = new(StringComparer.Ordinal);

    private readonly PluginManager pluginManager;
    private readonly ThemePalette palette;
    private readonly string thumbCacheDir;
    private readonly Action<InstalledPlugin> launchCallback;
    private readonly bool zh;

    private List<PluginCatalogEntry> loadedCatalog = new();
    private string activeFilter = "all"; // "all" | "desktop" | "mobile"
    private readonly HashSet<string> installingIds = new(StringComparer.Ordinal);

    static PluginsWindow()
    {
        SharedHttp.DefaultRequestHeaders.UserAgent.ParseAdd("MuseLauncher-Windows/1.3");
    }

    public PluginsWindow(
        PluginManager pluginManager,
        string appDataDir,
        bool isDarkTheme,
        Action<InstalledPlugin> launchCallback)
    {
        InitializeComponent();
        this.pluginManager = pluginManager;
        this.palette = ThemePalette.For(isDarkTheme);
        this.thumbCacheDir = Path.Combine(appDataDir, "PluginThumbCache");
        this.launchCallback = launchCallback;
        this.zh = Strings.IsChinese;

        ApplyThemeAndText();
        RenderInstalled();
        UpdateFilterVisuals();
        Loaded += (_, _) => _ = FetchCatalogAsync();
    }

    private void ApplyThemeAndText()
    {
        Title = zh ? "扩展插件市场" : "Plugin Market";
        RootGrid.Background = palette.WindowBg;
        HeaderBorder.Background = palette.DrawerBg;
        HeaderBorder.BorderBrush = palette.BorderBrush;
        FooterBorder.Background = palette.DrawerBg;
        FooterBorder.BorderBrush = palette.BorderBrush;

        TitleText.Text = zh ? "扩展插件市场" : "Plugin Market";
        TitleText.Foreground = palette.Foreground;
        SubtitleText.Text = zh
            ? "独立沙箱运行 · 支持 PC / 手机双端标记与实机封面预览"
            : "Isolated WebView2 sandbox · Clear PC / Mobile compatibility & cover previews";
        SubtitleText.Foreground = palette.MutedText;

        BtnImportZip.Content = zh ? "导入本地 .zip" : "Import .zip";
        BtnImportZip.Background = palette.Accent;
        BtnImportZip.Foreground = Brushes.White;

        BtnRefresh.Content = zh ? "刷新插件库" : "Refresh";
        BtnRefresh.Background = palette.ButtonBg;
        BtnRefresh.Foreground = palette.Foreground;
        BtnRefresh.BorderBrush = palette.BorderBrush;
        BtnRefresh.BorderThickness = new Thickness(1);

        BtnClose.Content = zh ? "关闭" : "Close";
        BtnClose.Background = palette.ButtonBg;
        BtnClose.Foreground = palette.SecondaryText;

        InstalledHeader.Foreground = palette.SecondaryText;
        EmptyInstalledCard.Background = palette.CardBg;
        EmptyInstalledCard.BorderBrush = palette.BorderBrush;
        EmptyInstalledText.Text = zh
            ? "暂未安装任何插件。可从下方官方在线插件市场一键安装，或点击右上角导入本地 .zip 包。"
            : "No plugins installed yet. Install from the Official Plugin Market below or import a local .zip.";
        EmptyInstalledText.Foreground = palette.MutedText;

        CatalogHeader.Text = zh ? "官方在线插件市场" : "Official Plugin Market";
        CatalogHeader.Foreground = palette.SecondaryText;
        CatalogStatusCard.Background = palette.CardBg;
        CatalogStatusCard.BorderBrush = palette.BorderBrush;
        CatalogStatusText.Foreground = palette.MutedText;

        BtnFilterAll.Content = zh ? "全部" : "All";
        BtnFilterDesktop.Content = zh ? "适配 PC" : "PC Ready";
        BtnFilterMobile.Content = zh ? "仅手机" : "Mobile Only";

        StatusBanner.Background = palette.RowActiveBg;
        StatusText.Foreground = palette.Accent;

        FooterNoteText.Text = zh
            ? "所有官方上架插件均通过 GitHub Release 审核与 SHA-256 完整性校验，运行在独立隔离目录中，无法读取账号 Cookie 或代理密码。"
            : "All listed plugins pass audited GitHub Release & SHA-256 verification and run in an isolated sandbox without access to account cookies or proxy credentials.";
        FooterNoteText.Foreground = palette.MutedText;
    }

    private void UpdateFilterVisuals()
    {
        StyleFilterBtn(BtnFilterAll, activeFilter == "all");
        StyleFilterBtn(BtnFilterDesktop, activeFilter == "desktop");
        StyleFilterBtn(BtnFilterMobile, activeFilter == "mobile");
    }

    private void StyleFilterBtn(Button btn, bool active)
    {
        btn.Background = active ? palette.Accent : palette.ButtonBg;
        btn.Foreground = active ? Brushes.White : palette.SecondaryText;
        btn.BorderBrush = active ? Brushes.Transparent : palette.BorderBrush;
        btn.BorderThickness = new Thickness(active ? 0 : 1);
    }

    private void ShowStatus(string? msg)
    {
        if (string.IsNullOrWhiteSpace(msg))
        {
            StatusBanner.Visibility = Visibility.Collapsed;
            return;
        }
        StatusText.Text = msg;
        StatusBanner.Visibility = Visibility.Visible;
    }

    private void RenderInstalled()
    {
        InstalledPanel.Children.Clear();
        var list = pluginManager.ListInstalled();
        InstalledHeader.Text = zh
            ? $"已安装插件 ({list.Count})"
            : $"Installed Plugins ({list.Count})";

        EmptyInstalledCard.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var plugin in list)
        {
            InstalledPanel.Children.Add(BuildInstalledCard(plugin));
        }
    }

    private UIElement BuildInstalledCard(InstalledPlugin plugin)
    {
        var card = new Border
        {
            Width = 398,
            Margin = new Thickness(0, 0, 12, 10),
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(12),
            Background = palette.CardBg,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
        };

        var stack = new StackPanel();
        var topRow = new DockPanel { LastChildFill = true };

        // Left 16:9 compact local thumbnail (96x54)
        var thumbBox = BuildThumbContainer(96, 54, 8, plugin.Manifest.Id, plugin.Manifest.DisplayName(zh), out var thumbImg);
        thumbBox.Margin = new Thickness(0, 0, 11, 0);
        DockPanel.SetDock(thumbBox, Dock.Left);
        var localThumb = pluginManager.GetInstalledThumbnailPath(plugin);
        if (!string.IsNullOrEmpty(localThumb))
        {
            var bmp = LoadBitmapFromFile(localThumb);
            if (bmp != null) thumbImg.Source = bmp;
        }
        topRow.Children.Add(thumbBox);

        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = plugin.Manifest.DisplayName(zh),
            Foreground = palette.Foreground,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        badgeRow.Children.Add(CreatePlatformBadge(plugin.Manifest.Platform, overlay: false));
        badgeRow.Children.Add(new TextBlock
        {
            Text = $"  v{plugin.Manifest.Version} · {PluginCatalogEntry.FormatBytes(plugin.InstalledBytes)}",
            Foreground = palette.MutedText,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        });
        meta.Children.Add(badgeRow);
        topRow.Children.Add(meta);
        stack.Children.Add(topRow);

        var desc = plugin.Manifest.DisplayDescription(zh);
        if (!string.IsNullOrEmpty(desc))
        {
            stack.Children.Add(new TextBlock
            {
                Text = desc,
                Foreground = palette.MutedText,
                FontSize = 11.5,
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 34,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var btnUninstall = new Button
        {
            Content = zh ? "卸载" : "Uninstall",
            Template = (ControlTemplate)Resources["PillBtnTemplate"],
            Background = palette.ButtonBg,
            Foreground = palette.SecondaryText,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        btnUninstall.Click += (_, _) =>
        {
            var confirm = MessageBox.Show(
                this,
                zh ? $"确定卸载插件「{plugin.Manifest.DisplayName(zh)}」？" : $"Uninstall plugin \"{plugin.Manifest.DisplayName(zh)}\"?",
                zh ? "卸载插件" : "Uninstall Plugin",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm == MessageBoxResult.Yes)
            {
                pluginManager.Uninstall(plugin.Manifest.Id, deleteSaveData: false);
                RenderInstalled();
                RenderCatalog();
            }
        };
        actions.Children.Add(btnUninstall);

        var btnLaunch = new Button
        {
            Content = zh ? "启动" : "Launch",
            Template = (ControlTemplate)Resources["PillBtnTemplate"],
            Background = palette.Accent,
            Foreground = Brushes.White,
            Padding = new Thickness(15, 5, 15, 5),
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        btnLaunch.Click += (_, _) => launchCallback(plugin);
        actions.Children.Add(btnLaunch);

        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private void RenderCatalog()
    {
        CatalogGrid.Children.Clear();
        var filtered = loadedCatalog.Where(e => activeFilter switch
        {
            "desktop" => e.IsDesktopCompatible,
            "mobile" => e.Platform == "mobile",
            _ => true,
        }).ToList();

        if (filtered.Count == 0)
        {
            CatalogStatusText.Text = zh ? "暂无符合当前筛选条件的在线插件。" : "No matching online plugins.";
            CatalogStatusCard.Visibility = Visibility.Visible;
            return;
        }
        CatalogStatusCard.Visibility = Visibility.Collapsed;

        foreach (var entry in filtered)
        {
            CatalogGrid.Children.Add(BuildCatalogCard(entry));
        }
    }

    private UIElement BuildCatalogCard(PluginCatalogEntry entry)
    {
        var existing = pluginManager.GetInstalled(entry.Id);
        var hasUpdate = existing != null && AppUpdateHelper.IsNewerVersion(entry.Version, existing.Manifest.Version);

        var card = new Border
        {
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(11),
            CornerRadius = new CornerRadius(14),
            Background = palette.CardBg,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
        };

        var stack = new StackPanel();

        // 16:9 Rounded Cover Banner (approx 370x192)
        var banner = BuildThumbContainer(double.NaN, 186, 10, entry.Id, entry.DisplayName(zh), out var coverImg);
        if (!string.IsNullOrEmpty(entry.ThumbnailUrl))
        {
            _ = LoadRemoteThumbnailAsync(entry.ThumbnailUrl, entry.Id, coverImg);
        }

        // Subtle scrim gradient overlay
        banner.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(0x55, 0, 0, 0), 0.0),
                    new(Color.FromArgb(0x00, 0, 0, 0), 0.5),
                    new(Color.FromArgb(0x88, 0, 0, 0), 1.0),
                },
            },
            IsHitTestVisible = false,
        });

        // Floating Top-Left Platform Pill + Top-Right Version Pill
        var overlayRow = new DockPanel
        {
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(9),
            LastChildFill = false,
        };
        var platPill = CreatePlatformBadge(entry.Platform, overlay: true);
        DockPanel.SetDock(platPill, Dock.Left);
        overlayRow.Children.Add(platPill);

        var verPill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x0F, 0x17, 0x2A)),
            CornerRadius = new CornerRadius(99),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            Child = new TextBlock
            {
                Text = "v" + entry.Version,
                Foreground = Brushes.White,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
            },
        };
        DockPanel.SetDock(verPill, Dock.Right);
        overlayRow.Children.Add(verPill);
        banner.Children.Add(overlayRow);
        stack.Children.Add(banner);

        // Title + Author/Size + Install/Update Button
        var titleRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = true };

        var btnAction = new Button
        {
            Template = (ControlTemplate)Resources["PillBtnTemplate"],
            Padding = new Thickness(13, 6, 13, 6),
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        DockPanel.SetDock(btnAction, Dock.Right);
        if (installingIds.Contains(entry.Id))
        {
            btnAction.Content = "…";
            btnAction.IsEnabled = false;
            btnAction.Background = palette.ButtonBg;
            btnAction.Foreground = palette.MutedText;
        }
        else if (existing == null || hasUpdate)
        {
            btnAction.Content = hasUpdate ? (zh ? "更新" : "Update") : (zh ? "安装" : "Install");
            btnAction.Background = palette.Accent;
            btnAction.Foreground = Brushes.White;
            btnAction.Click += (_, _) => _ = InstallCatalogEntryAsync(entry);
        }
        else
        {
            btnAction.Content = zh ? "已安装" : "Installed";
            btnAction.IsEnabled = false;
            btnAction.Background = palette.ButtonBg;
            btnAction.Foreground = palette.MutedText;
        }
        titleRow.Children.Add(btnAction);

        var meta = new StackPanel { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = entry.DisplayName(zh),
            Foreground = palette.Foreground,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var metaParts = new[] { entry.Author, entry.FormattedSize }.Where(s => !string.IsNullOrEmpty(s));
        var metaStr = string.Join(" · ", metaParts);
        if (!string.IsNullOrEmpty(metaStr))
        {
            meta.Children.Add(new TextBlock
            {
                Text = metaStr,
                Foreground = palette.MutedText,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
            });
        }
        titleRow.Children.Add(meta);
        stack.Children.Add(titleRow);

        var desc = entry.DisplayDescription(zh);
        if (!string.IsNullOrEmpty(desc))
        {
            stack.Children.Add(new TextBlock
            {
                Text = desc,
                Foreground = palette.MutedText,
                FontSize = 11.5,
                LineHeight = 17,
                Margin = new Thickness(0, 7, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 36,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        if (!entry.IsDesktopCompatible)
        {
            stack.Children.Add(new TextBlock
            {
                Text = zh
                    ? "⚠ 主要适配手机端，PC 窗口下操作与排版可能偏窄"
                    : "⚠ Optimized for mobile — desktop layout may be narrow",
                Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
                FontSize = 10.5,
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        card.Child = stack;
        return card;
    }

    private Border CreatePlatformBadge(string platform, bool overlay)
    {
        var norm = PluginManifest.NormalizePlatform(platform);
        Color bg;
        Color fg;
        if (norm == "mobile")
        {
            bg = overlay ? Color.FromArgb(0xE0, 0x1D, 0x4E, 0xD8) : Color.FromArgb(0x28, 0x25, 0x63, 0xEB);
            fg = overlay ? Colors.White : Color.FromRgb(0x60, 0xA5, 0xFA);
        }
        else if (norm == "desktop")
        {
            bg = overlay ? Color.FromArgb(0xE0, 0x02, 0x84, 0xC7) : Color.FromArgb(0x28, 0x02, 0x84, 0xC7);
            fg = overlay ? Colors.White : Color.FromRgb(0x38, 0xBD, 0xF8);
        }
        else
        {
            bg = overlay ? Color.FromArgb(0xE0, 0x04, 0x78, 0x57) : Color.FromArgb(0x28, 0x10, 0xB9, 0x81);
            fg = overlay ? Colors.White : Color.FromRgb(0x34, 0xD3, 0x99);
        }

        return new Border
        {
            Background = new SolidColorBrush(bg),
            CornerRadius = new CornerRadius(99),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            Child = new TextBlock
            {
                Text = PluginManifest.FormatPlatformLabel(norm, zh),
                Foreground = new SolidColorBrush(fg),
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
            },
        };
    }

    private Grid BuildThumbContainer(double width, double height, double radius, string seedId, string label, out Image img)
    {
        var grid = new Grid { Height = height, ClipToBounds = true };
        if (!double.IsNaN(width)) grid.Width = width;

        var hash = Math.Abs((seedId ?? "muse").GetHashCode());
        var palettes = new (Color c1, Color c2)[]
        {
            (Color.FromRgb(0x16, 0x22, 0x2E), Color.FromRgb(0x0E, 0x17, 0x22)),
            (Color.FromRgb(0x1B, 0x24, 0x32), Color.FromRgb(0x10, 0x15, 0x1F)),
            (Color.FromRgb(0x1F, 0x1D, 0x2B), Color.FromRgb(0x12, 0x10, 0x1A)),
            (Color.FromRgb(0x15, 0x25, 0x24), Color.FromRgb(0x0D, 0x17, 0x17)),
        };
        var pair = palettes[hash % palettes.Length];

        var bgBorder = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = new LinearGradientBrush(pair.c1, pair.c2, new Point(0, 0), new Point(1, 1)),
            ClipToBounds = true,
        };

        var inner = new Grid();
        inner.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(label) ? "M" : label.Substring(0, 1),
            Foreground = new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)),
            FontSize = height > 90 ? 32 : 18,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });

        img = new Image { Stretch = Stretch.UniformToFill };
        inner.Children.Add(img);
        bgBorder.Child = inner;

        grid.SizeChanged += (_, e) =>
        {
            bgBorder.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), radius, radius);
        };
        grid.Children.Add(bgBorder);
        return grid;
    }

    private async Task LoadRemoteThumbnailAsync(string url, string id, Image target)
    {
        if (ThumbMemoryCache.TryGetValue(url, out var cached))
        {
            target.Source = cached;
            return;
        }
        try
        {
            Directory.CreateDirectory(thumbCacheDir);
            var diskPath = Path.Combine(thumbCacheDir, $"{Math.Abs(url.GetHashCode())}_{id}.img");
            byte[] bytes;
            if (File.Exists(diskPath) && new FileInfo(diskPath).Length > 0)
            {
                bytes = await File.ReadAllBytesAsync(diskPath);
            }
            else
            {
                bytes = await SharedHttp.GetByteArrayAsync(url);
                if (bytes.Length == 0 || bytes.Length > PluginManager.MaxThumbnailBytes) return;
                try { await File.WriteAllBytesAsync(diskPath, bytes); } catch { }
            }

            var bmp = LoadBitmapFromBytes(bytes);
            if (bmp != null)
            {
                ThumbMemoryCache[url] = bmp;
                Dispatcher.Invoke(() => target.Source = bmp);
            }
        }
        catch
        {
            // Keep placeholder gradient on failure
        }
    }

    private static BitmapImage? LoadBitmapFromFile(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            return LoadBitmapFromBytes(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? LoadBitmapFromBytes(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private async Task FetchCatalogAsync()
    {
        BtnRefresh.IsEnabled = false;
        CatalogStatusText.Text = zh ? "正在获取官方在线插件清单…" : "Fetching official plugin catalog…";
        CatalogStatusCard.Visibility = Visibility.Visible;
        try
        {
            var raw = await SharedHttp.GetStringAsync(PluginManager.DefaultCatalogUrl);
            loadedCatalog = PluginManager.ParseCatalogJson(raw);
            RenderCatalog();
        }
        catch (Exception ex)
        {
            CatalogStatusText.Text = zh
                ? $"获取在线插件库失败：{ex.Message}"
                : $"Failed to fetch catalog: {ex.Message}";
            CatalogStatusCard.Visibility = Visibility.Visible;
        }
        finally
        {
            BtnRefresh.IsEnabled = true;
        }
    }

    private async Task InstallCatalogEntryAsync(PluginCatalogEntry entry)
    {
        if (!installingIds.Add(entry.Id)) return;
        RenderCatalog();
        ShowStatus(zh ? $"正在下载并校验：{entry.DisplayName(zh)}…" : $"Downloading & verifying: {entry.DisplayName(zh)}…");
        try
        {
            var zipBytes = await SharedHttp.GetByteArrayAsync(entry.DownloadUrl);
            var installed = await Task.Run(() => pluginManager.InstallFromZipData(zipBytes, entry.Sha256));
            ShowStatus(zh ? $"已安装：{installed.Manifest.DisplayName(zh)} (v{installed.Manifest.Version})"
                : $"Installed: {installed.Manifest.DisplayName(zh)} (v{installed.Manifest.Version})");
            RenderInstalled();
        }
        catch (Exception ex)
        {
            ShowStatus(zh ? $"安装失败：{ex.Message}" : $"Install failed: {ex.Message}");
        }
        finally
        {
            installingIds.Remove(entry.Id);
            RenderCatalog();
        }
    }

    private void OnImportZipClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = zh ? "选择插件压缩包 (.zip)" : "Select Plugin Package (.zip)",
            Filter = "Plugin ZIP (*.zip)|*.zip|All Files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var bytes = File.ReadAllBytes(dlg.FileName);
            var installed = pluginManager.InstallFromZipData(bytes);
            ShowStatus(zh ? $"已从本地导入：{installed.Manifest.DisplayName(zh)}" : $"Imported: {installed.Manifest.DisplayName(zh)}");
            RenderInstalled();
            RenderCatalog();
        }
        catch (Exception ex)
        {
            ShowStatus(zh ? $"导入失败：{ex.Message}" : $"Import failed: {ex.Message}");
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = FetchCatalogAsync();

    private void OnFilterAllClick(object sender, RoutedEventArgs e)
    {
        activeFilter = "all";
        UpdateFilterVisuals();
        RenderCatalog();
    }

    private void OnFilterDesktopClick(object sender, RoutedEventArgs e)
    {
        activeFilter = "desktop";
        UpdateFilterVisuals();
        RenderCatalog();
    }

    private void OnFilterMobileClick(object sender, RoutedEventArgs e)
    {
        activeFilter = "mobile";
        UpdateFilterVisuals();
        RenderCatalog();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

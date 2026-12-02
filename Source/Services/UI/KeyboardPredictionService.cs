using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace AnikiHelper.Services.UI
{
    /// <summary>
    /// Adds a row of word predictions to Playnite's fullscreen keyboard, between the text box and
    /// the keys. Works wherever that keyboard opens (library search, Spotify search, browser).
    /// The far-left chip is the word being typed; pressing any chip adds that word to a personal
    /// dictionary (suggested first from then on) and puts a space after it. D-pad up from the top
    /// row reaches the row; holding LT jumps there and releasing LT goes back to the key you were
    /// on (a quick tap stays in the row).
    /// </summary>
    public sealed class KeyboardPredictionService : IDisposable
    {
        private const int Slots = 6;
        private const int MaxChars = 28;
        private static KeyboardPredictionService current;
        private static bool handlerRegistered;

        private readonly IPlayniteAPI api;
        private readonly ILogger logger;
        private readonly KeyboardPredictor predictor;
        private DateTime gamesLoadedUtc = DateTime.MinValue;
        private int gamesLoadedCount = -1;
        private bool lexiconLoaded;

        public KeyboardPredictionService(IPlayniteAPI api, string dataDir, ILogger logger)
        {
            this.api = api;
            this.logger = logger;
            predictor = new KeyboardPredictor(dataDir);
        }

        public void Start()
        {
            current = this;
            if (!handlerRegistered)
            {
                handlerRegistered = true;
                EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                    new RoutedEventHandler((s, e) => current?.OnWindowLoaded(s as Window)));
            }

            Task.Run(() =>
            {
                try
                {
                    using (var res = typeof(KeyboardPredictionService).Assembly.GetManifestResourceStream("AnikiHelper.Predictions.lexicon.tsv.gz"))
                    {
                        if (res != null)
                        {
                            predictor.LoadLexicon(res);
                            lexiconLoaded = true;
                        }
                        else
                        {
                            logger?.Warn("[AnikiHelper][Predict] Word list resource missing.");
                        }
                    }

                    predictor.LoadPersonal();
                }
                catch (Exception ex)
                {
                    logger?.Warn(ex, "[AnikiHelper][Predict] Could not load the word list.");
                }
            });

            RefreshGames();
        }

        private void RefreshGames()
        {
            try
            {
                var games = api?.Database?.Games;
                if (games == null)
                {
                    return;
                }

                if (games.Count == gamesLoadedCount && DateTime.UtcNow - gamesLoadedUtc < TimeSpan.FromMinutes(10))
                {
                    return;
                }

                gamesLoadedCount = games.Count;
                gamesLoadedUtc = DateTime.UtcNow;
                var names = games.Where(g => g != null && !g.Hidden && !string.IsNullOrWhiteSpace(g.Name))
                    .Select(g => g.Name).ToList();
                Task.Run(() =>
                {
                    try { predictor.SetLibraryNames(names); } catch { }
                });
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Predict] Could not read game names.");
            }
        }

        private void OnWindowLoaded(Window window)
        {
            if (window == null || window.GetType().FullName != "Playnite.FullscreenApp.Windows.TextInputWindow")
            {
                return;
            }

            try
            {
                RefreshGames();
                new Session(this, window).Attach();
            }
            catch (Exception ex)
            {
                logger?.Warn(ex, "[AnikiHelper][Predict] Could not add predictions to the keyboard.");
            }
        }

        public void Dispose()
        {
            try { predictor.Save(); } catch { }
            if (current == this)
            {
                current = null;
            }
        }

        /// <summary>One open keyboard window.</summary>
        private sealed class Session
        {
            private static PropertyInfo controllerButtonProp;
            private readonly KeyboardPredictionService owner;
            private readonly Window window;
            private readonly List<Button> chips = new List<Button>();
            private readonly List<KeyboardSuggestion> shown = new List<KeyboardSuggestion>();
            private TextBox textBox;
            private TextBlock placeholder;
            private Border bar;
            private Grid content;
            private Grid keysGrid;
            private bool refreshQueued;
            private bool ltDown;
            private DateTime ltPressedUtc;
            private bool ltJumped;
            private IInputElement returnTo;
            private Button lastKey;

            public Session(KeyboardPredictionService owner, Window window)
            {
                this.owner = owner;
                this.window = window;
            }

            public void Attach()
            {
                textBox = window.FindName("TextInputText") as TextBox;
                var keys = window.FindName("GridInput") as Grid;
                var stack = keys?.Parent as StackPanel;
                if (textBox == null || keys == null || stack == null)
                {
                    owner.logger?.Warn("[AnikiHelper][Predict] Keyboard layout not recognised; predictions skipped.");
                    return;
                }

                keysGrid = keys;
                bar = BuildBar(keys);
                stack.Children.Insert(0, bar);
                try
                {
                    ReworkKeys(keys);
                }
                catch (Exception ex)
                {
                    owner.logger?.Warn(ex, "[AnikiHelper][Predict] Could not rearrange the keyboard keys.");
                }

                textBox.TextChanged += (s, e) => QueueRefresh();
                window.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKey), true);
                window.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnKey), true);
                window.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(OnKey), true);
                window.AddHandler(UIElement.PreviewKeyUpEvent, new KeyEventHandler(OnPreviewKey), true);
                window.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnFocus), true);
                window.Closing += (s, e) => { StopBackspaceRepeat(); StopMouseGate(); OnClosing(); };
                window.Deactivated += (s, e) => StopBackspaceRepeat();
                StartMouseGate();
                Refresh();
            }

            // Android-style second page: the number row stays, these replace the three letter rows.
            private static readonly string[][] SymbolRows =
            {
                new[] { "+", "×", "÷", "=", "/", "_", "<", ">", "[", "]" },
                new[] { "!", "@", "#", "$", "%", "^", "&", "*", "(", ")" },
                new[] { "-", "'", "\"", ":", ";", ",", "?", ".", "~", "|" }
            };

            private readonly Dictionary<Button, string> letterKeys = new Dictionary<Button, string>();
            private Button symbolToggle;
            private bool symbolMode;

            /// <summary>
            /// Right column: Done (top), Clear, .com, Cancel (bottom). Bottom row: the old Clear
            /// spot becomes "@?!", which swaps the letters for a page of symbols.
            /// </summary>
            private void ReworkKeys(Grid keys)
            {
                Button done = null, cancel = null, clear = null;
                foreach (var child in keys.Children.OfType<Button>())
                {
                    var row = Grid.GetRow(child);
                    var col = Grid.GetColumn(child);
                    if (col == 10 && row == 1) done = child;
                    else if (col == 10 && row == 3) cancel = child;
                    else if (row == 4 && col == 8) clear = child;
                    else if (row >= 1 && row <= 3 && col <= 9 && child.Command == null)
                    {
                        var text = child.Content as string;
                        if (text != null && text.Length == 1)
                        {
                            letterKeys[child] = text.ToLowerInvariant() == text ? text : text.ToLowerInvariant();
                        }
                    }
                }

                if (done == null || cancel == null || clear == null)
                {
                    owner.logger?.Warn("[AnikiHelper][Predict] Keyboard keys not where expected; layout left as is.");
                    return;
                }

                var buttonType = done.GetType();

                // 1: Done, top half of the old Done key.
                Grid.SetRowSpan(done, 1);

                // 2: Clear, moved up from the bottom row (stacked like Done).
                Grid.SetRow(clear, 2);
                Grid.SetColumn(clear, 10);
                Grid.SetColumnSpan(clear, 1);
                var clearContent = clear.Content as StackPanel;
                if (clearContent != null)
                {
                    clearContent.Orientation = Orientation.Vertical;
                    foreach (var part in clearContent.Children.OfType<FrameworkElement>())
                    {
                        part.Margin = part is ContentControl ? new Thickness(0, 0, 0, 5) : new Thickness(0);
                        part.HorizontalAlignment = HorizontalAlignment.Center;
                    }
                }

                // 3: ".com" (no command: the keyboard types the key's text, like any letter).
                var dotCom = Activator.CreateInstance(buttonType) as Button;
                if (dotCom != null)
                {
                    dotCom.Content = ".com";
                    Grid.SetRow(dotCom, 3);
                    Grid.SetColumn(dotCom, 10);
                    keys.Children.Add(dotCom);
                }

                // 4: Cancel, bottom half of its old spot.
                Grid.SetRow(cancel, 4);
                Grid.SetRowSpan(cancel, 1);

                // 5: "@?!" page switch where Clear was.
                symbolToggle = Activator.CreateInstance(buttonType) as Button;
                if (symbolToggle != null)
                {
                    symbolToggle.Content = "@?!";
                    symbolToggle.Command = new ActionCommand(ToggleSymbols); // a command, so it isn't typed
                    Grid.SetRow(symbolToggle, 4);
                    Grid.SetColumn(symbolToggle, 8);
                    Grid.SetColumnSpan(symbolToggle, 2);
                    keys.Children.Add(symbolToggle);
                }
            }

            private void ToggleSymbols()
            {
                symbolMode = !symbolMode;
                var caps = false;
                try
                {
                    var field = window.GetType().GetField("capsEnabled", BindingFlags.Instance | BindingFlags.NonPublic);
                    caps = field != null && (bool)field.GetValue(window);
                }
                catch
                {
                }

                foreach (var kv in letterKeys)
                {
                    var row = Grid.GetRow(kv.Key) - 1;
                    var col = Grid.GetColumn(kv.Key);
                    if (symbolMode && row >= 0 && row < SymbolRows.Length && col < SymbolRows[row].Length)
                    {
                        kv.Key.Content = SymbolRows[row][col];
                    }
                    else
                    {
                        kv.Key.Content = caps ? kv.Value.ToUpperInvariant() : kv.Value;
                    }
                }

                if (symbolToggle != null)
                {
                    symbolToggle.Content = symbolMode ? "abc" : "@?!";
                }
            }

            private sealed class ActionCommand : ICommand
            {
                private readonly Action action;

                public ActionCommand(Action action)
                {
                    this.action = action;
                }

                public event EventHandler CanExecuteChanged
                {
                    add { }
                    remove { }
                }

                public bool CanExecute(object parameter)
                {
                    return true;
                }

                public void Execute(object parameter)
                {
                    action?.Invoke();
                }
            }

            private Border BuildBar(Grid keys)
            {
                var keyStyle = window.TryFindResource("TextInputButton") as Style;
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center
                };
                KeyboardNavigation.SetDirectionalNavigation(row, KeyboardNavigationMode.Continue);

                var buttonType = window.GetType().Assembly.GetType("Playnite.FullscreenApp.Controls.ButtonEx");
                for (var i = 0; i < Slots; i++)
                {
                    Button chip = null;
                    try
                    {
                        if (buttonType != null)
                        {
                            chip = Activator.CreateInstance(buttonType) as Button; // A presses it like the keys
                        }
                    }
                    catch
                    {
                    }

                    chip = chip ?? new Button();
                    chip.Style = MakeChipStyle(chip.GetType(), keyStyle);
                    chip.Visibility = Visibility.Collapsed;
                    chip.Tag = i;
                    chip.Click += OnChipClick;
                    chips.Add(chip);
                    row.Children.Add(chip);
                }

                placeholder = new TextBlock
                {
                    Text = "Suggestions appear as you type",
                    FontSize = 22,
                    Foreground = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                    IsHitTestVisible = false
                };
                var textStyle = window.TryFindResource("TextBlockBaseStyle") as Style;
                if (textStyle != null)
                {
                    placeholder.Style = textStyle;
                    placeholder.FontSize = 22;
                    placeholder.Foreground = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF));
                }

                var hint = BuildTriggerHint();
                var dock = new DockPanel { LastChildFill = true };
                DockPanel.SetDock(hint, Dock.Left);
                dock.Children.Add(hint);
                content = new Grid();
                content.Children.Add(placeholder);
                content.Children.Add(row);
                dock.Children.Add(content);

                var border = new Border
                {
                    Height = 76,
                    Margin = new Thickness(4, 2, 4, 6),
                    Padding = new Thickness(10, 0, 6, 0),
                    CornerRadius = new CornerRadius(10),
                    Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                    Child = dock,
                    SnapsToDevicePixels = true
                };
                return border;
            }

            private FrameworkElement BuildTriggerHint()
            {
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(7),
                    Background = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
                    Padding = new Thickness(7, 1, 7, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "LT",
                        FontSize = 15,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x1C, 0x22, 0x3A))
                    }
                };
                var hold = new TextBlock
                {
                    Text = "Hold",
                    FontSize = 15,
                    Foreground = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                var panel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 12, 0)
                };
                panel.Children.Add(hold);
                panel.Children.Add(pill);
                return panel;
            }

            private static Style MakeChipStyle(Type type, Style keyStyle)
            {
                if (keyStyle != null && keyStyle.TargetType != null && keyStyle.TargetType.IsAssignableFrom(type))
                {
                    // Same look as the theme's keys, just shorter and sized to the word.
                    var s = new Style(type, keyStyle);
                    s.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0.0));
                    s.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 96.0));
                    s.Setters.Add(new Setter(FrameworkElement.HeightProperty, 60.0));
                    s.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14, 0, 14, 0)));
                    s.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(4, 0, 4, 0)));
                    s.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
                    return s;
                }

                const string xaml =
                    "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
                    "<Setter Property='FocusVisualStyle' Value='{x:Null}'/><Setter Property='Margin' Value='4,0'/><Setter Property='Height' Value='60'/>" +
                    "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>" +
                    "<Border x:Name='Card' CornerRadius='10' Background='#1AFFFFFF' BorderBrush='#35FFFFFF' BorderThickness='2' Padding='22,0' MinWidth='96'>" +
                    "<TextBlock Text='{TemplateBinding Content}' FontSize='24' Foreground='White' VerticalAlignment='Center' HorizontalAlignment='Center'/></Border>" +
                    "<ControlTemplate.Triggers><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Card' Property='BorderBrush' Value='#A0FFFFFF'/>" +
                    "<Setter TargetName='Card' Property='Background' Value='#8034C759'/></Trigger></ControlTemplate.Triggers>" +
                    "</ControlTemplate></Setter.Value></Setter></Style>";
                var style = (Style)XamlReader.Parse(xaml);
                return type == typeof(Button) ? style : new Style(type, style);
            }

            private void QueueRefresh()
            {
                if (refreshQueued)
                {
                    return;
                }

                refreshQueued = true;
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    refreshQueued = false;
                    Refresh();
                }), DispatcherPriority.Input);
            }

            private void Refresh()
            {
                List<KeyboardSuggestion> list;
                try
                {
                    list = owner.predictor.Predict(textBox.Text, Slots);
                }
                catch (Exception ex)
                {
                    owner.logger?.Warn(ex, "[AnikiHelper][Predict] Prediction failed.");
                    list = new List<KeyboardSuggestion>();
                }

                var focusedIndex = chips.FindIndex(c => c.IsKeyboardFocused);
                shown.Clear();
                shown.AddRange(list);
                for (var i = 0; i < chips.Count; i++)
                {
                    var chip = chips[i];
                    if (i < list.Count)
                    {
                        chip.Content = Shorten(list[i].Display);
                        chip.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        chip.Content = null;
                        chip.Visibility = Visibility.Collapsed;
                    }
                }

                // Only as many as fit on one line; the rest are dropped rather than spilling out.
                var available = content.ActualWidth > 0 ? content.ActualWidth
                    : Math.Max(600, (keysGrid.ActualWidth > 0 ? keysGrid.ActualWidth : 1180) - 110);
                double used = 0;
                var visible = 0;
                for (var i = 0; i < chips.Count && i < list.Count; i++)
                {
                    var chip = chips[i];
                    chip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var w = chip.DesiredSize.Width;
                    if (visible > 0 && used + w > available)
                    {
                        chip.Visibility = Visibility.Collapsed;
                        continue;
                    }

                    used += w;
                    visible++;
                }

                placeholder.Text = textBox.Text.Trim().Length == 0 || !owner.lexiconLoaded
                    ? "Suggestions appear as you type"
                    : "No suggestions";

                placeholder.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

                // Keep the controller in the row if it was there.
                if (focusedIndex >= 0)
                {
                    if (list.Count > 0)
                    {
                        var target = -1;
                        for (var i = 0; i < chips.Count; i++)
                        {
                            if (chips[i].Visibility == Visibility.Visible && (target < 0 || i <= focusedIndex))
                            {
                                target = i;
                            }
                        }

                        FocusChip(target);
                    }
                    else
                    {
                        FocusBackToKeys();
                    }
                }
            }

            private static string Shorten(string s)
            {
                if (string.IsNullOrEmpty(s) || s.Length <= MaxChars)
                {
                    return s;
                }

                return s.Substring(0, MaxChars - 1).TrimEnd() + "…";
            }

            private void OnChipClick(object sender, RoutedEventArgs e)
            {
                var index = (int)((Button)sender).Tag;
                if (index < 0 || index >= shown.Count)
                {
                    return;
                }

                var pick = shown[index];
                var before = textBox.Text;
                var cut = before.LastIndexOf(' ');
                var previousWord = pick.Kind == SuggestionKind.NextWord ? before : (cut >= 0 ? before.Substring(0, cut) : string.Empty);
                previousWord = previousWord.TrimEnd();
                previousWord = previousWord.Substring(previousWord.LastIndexOf(' ') + 1);
                owner.predictor.Learn(pick.Word, previousWord);
                var p = owner.predictor;
                Task.Run(() => p.Save());

                textBox.Text = pick.Result;
                textBox.CaretIndex = textBox.Text.Length;
                ltJumped = false;
                // Back to typing; the row refreshes for the next word.
                window.Dispatcher.BeginInvoke(new Action(FocusBackToKeys), DispatcherPriority.Input);
                e.Handled = true;
            }

            private void OnFocus(object sender, KeyboardFocusChangedEventArgs e)
            {
                var b = e.NewFocus as Button;
                if (b != null && !chips.Contains(b))
                {
                    lastKey = b;
                }
            }

            private bool FocusChip(int index)
            {
                if (index < 0 || index >= chips.Count || chips[index].Visibility != Visibility.Visible)
                {
                    return false;
                }

                chips[index].Focus();
                Keyboard.Focus(chips[index]);
                return true;
            }

            private void FocusBackToKeys()
            {
                var target = returnTo as UIElement;
                if (target == null || !target.IsVisible || chips.Contains(target as Button))
                {
                    target = lastKey ?? window.FindName("Button1") as UIElement;
                }

                returnTo = null;
                if (target != null)
                {
                    target.Focus();
                    Keyboard.Focus(target);
                }
            }

            private bool IsTriggerLeft(KeyEventArgs e)
            {
                return ControllerButton(e) == "TriggerLeft";
            }

            /// <summary>Playnite's controller events carry the pad button; null for real keys.</summary>
            private static string ControllerButton(KeyEventArgs e)
            {
                if (e.GetType().Name != "GameControllerInputEventArgs")
                {
                    return null;
                }

                try
                {
                    if (controllerButtonProp == null)
                    {
                        controllerButtonProp = e.GetType().GetProperty("Button");
                    }

                    return controllerButtonProp?.GetValue(e)?.ToString();
                }
                catch
                {
                    return null;
                }
            }

            private static FocusNavigationDirection? NavDirection(string button)
            {
                switch (button)
                {
                    case "DPadUp":
                    case "LeftStickUp":
                        return FocusNavigationDirection.Up;
                    case "DPadDown":
                    case "LeftStickDown":
                        return FocusNavigationDirection.Down;
                    case "DPadLeft":
                    case "LeftStickLeft":
                        return FocusNavigationDirection.Left;
                    case "DPadRight":
                    case "LeftStickRight":
                        return FocusNavigationDirection.Right;
                    default:
                        return null;
                }
            }

            private void MoveFocusFallback(FocusNavigationDirection direction)
            {
                var from = Keyboard.FocusedElement as UIElement;
                if (from == null || Window.GetWindow(from) != window)
                {
                    from = (UIElement)lastKey ?? window.FindName("Button1") as UIElement;
                    from?.Focus();
                    if (from == null)
                    {
                        return;
                    }
                }

                // The text box handles Up/Down itself in Playnite; same result here.
                from.MoveFocus(new TraversalRequest(direction));
            }

            private static bool IsDown(KeyEventArgs e)
            {
                return e.RoutedEvent == UIElement.KeyDownEvent || e.RoutedEvent == Keyboard.KeyDownEvent ||
                       e.RoutedEvent == UIElement.PreviewKeyDownEvent || e.RoutedEvent == Keyboard.PreviewKeyDownEvent;
            }

            // ----- hold X: keep deleting (Playnite only deletes once per press) -----
            private DispatcherTimer backspaceRepeat;

            private void StartBackspaceRepeat()
            {
                if (backspaceRepeat == null)
                {
                    backspaceRepeat = new DispatcherTimer(DispatcherPriority.Input);
                    backspaceRepeat.Tick += (s, e) =>
                    {
                        backspaceRepeat.Interval = TimeSpan.FromMilliseconds(55);
                        var text = textBox.Text ?? string.Empty;
                        if (text.Length == 0)
                        {
                            StopBackspaceRepeat();
                            return;
                        }

                        textBox.Text = text.Substring(0, text.Length - 1);
                        textBox.CaretIndex = textBox.Text.Length;
                    };
                }

                backspaceRepeat.Stop();
                backspaceRepeat.Interval = TimeSpan.FromMilliseconds(420); // the press itself already deleted one
                backspaceRepeat.Start();
            }

            private void StopBackspaceRepeat()
            {
                backspaceRepeat?.Stop();
            }

            // ----- mouse gate: keys only react to the mouse after it really moves -----
            // A parked (or auto-hidden) pointer sat over a key and lit it up, so it looked like
            // two keys were selected. Hit-testing is off until the mouse moves, and goes off again
            // after 5 s without movement or on any controller/keyboard press.
            private DispatcherTimer mouseGate;
            private CursorPoint mouseLast;
            private DateTime mouseMoveUtc = DateTime.MinValue;
            private bool mouseActive = true;

            private void StartMouseGate()
            {
                GetCursorPos(out mouseLast);
                SetMouseActive(false);
                mouseGate = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(100) };
                mouseGate.Tick += (s, e) =>
                {
                    CursorPoint p;
                    if (!GetCursorPos(out p))
                    {
                        return;
                    }

                    if (p.X != mouseLast.X || p.Y != mouseLast.Y)
                    {
                        mouseLast = p;
                        mouseMoveUtc = DateTime.UtcNow;
                        SetMouseActive(true);
                    }
                    else if (mouseActive && DateTime.UtcNow - mouseMoveUtc > TimeSpan.FromSeconds(5))
                    {
                        SetMouseActive(false);
                    }
                };
                mouseGate.Start();
            }

            private void StopMouseGate()
            {
                mouseGate?.Stop();
            }

            private void SetMouseActive(bool active)
            {
                if (mouseActive == active)
                {
                    return;
                }

                mouseActive = active;
                var root = window.Content as UIElement;
                if (root != null)
                {
                    root.IsHitTestVisible = active;
                }
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            private struct CursorPoint
            {
                public int X;
                public int Y;
            }

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool GetCursorPos(out CursorPoint point);

            // Real/emulated keyboard: Playnite also turns LT into Page Up.
            private void OnPreviewKey(object sender, KeyEventArgs e)
            {
                if (IsDown(e))
                {
                    SetMouseActive(false);
                }

                if (e.Key == Key.PageUp && !(e.GetType().Name == "GameControllerInputEventArgs"))
                {
                    if (e.RoutedEvent == UIElement.PreviewKeyDownEvent || e.RoutedEvent == Keyboard.PreviewKeyDownEvent)
                    {
                        TriggerPressed();
                    }
                    else
                    {
                        TriggerReleased();
                    }

                    e.Handled = true;
                }
            }

            private void OnKey(object sender, KeyEventArgs e)
            {
                var button = ControllerButton(e);
                if (button != null && IsDown(e))
                {
                    SetMouseActive(false);
                }

                if (button == "X")
                {
                    if (IsDown(e)) StartBackspaceRepeat(); else StopBackspaceRepeat();
                    return;
                }

                // Playnite moves around by sending arrow keys to the *active* window. When this
                // keyboard is up over something that kept activation (the browser), those arrows
                // go elsewhere, so move here from the controller event itself instead.
                if (button != null && IsDown(e) && !window.IsActive)
                {
                    var direction = NavDirection(button);
                    if (direction.HasValue)
                    {
                        MoveFocusFallback(direction.Value);
                        e.Handled = true;
                        return;
                    }
                }

                if (!IsTriggerLeft(e))
                {
                    return;
                }

                if (e.RoutedEvent == UIElement.KeyDownEvent || e.RoutedEvent == Keyboard.KeyDownEvent)
                {
                    TriggerPressed();
                }
                else
                {
                    TriggerReleased();
                }
            }

            private void TriggerPressed()
            {
                if (ltDown)
                {
                    return; // held: Playnite repeats it
                }

                ltDown = true;
                ltPressedUtc = DateTime.UtcNow;
                if (chips.Any(c => c.IsKeyboardFocused))
                {
                    ltJumped = false;
                    return;
                }

                var focused = Keyboard.FocusedElement;
                if (FocusChip(0))
                {
                    returnTo = focused;
                    ltJumped = true;
                }
            }

            private void TriggerReleased()
            {
                if (!ltDown)
                {
                    return;
                }

                ltDown = false;
                var held = DateTime.UtcNow - ltPressedUtc > TimeSpan.FromMilliseconds(320);
                if (ltJumped && held && chips.Any(c => c.IsKeyboardFocused))
                {
                    FocusBackToKeys();
                }

                ltJumped = false;
            }

            private void OnClosing()
            {
                try
                {
                    // Words picked from the row leave a trailing space; don't pass it on.
                    if (textBox.Text.EndsWith(" ", StringComparison.Ordinal))
                    {
                        textBox.Text = textBox.Text.TrimEnd();
                    }

                    var p = owner.predictor;
                    Task.Run(() => p.Save());
                }
                catch
                {
                }
            }
        }
    }
}

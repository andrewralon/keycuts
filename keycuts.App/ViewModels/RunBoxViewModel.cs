using System;
using System.Collections.Generic;
using System.Linq;
using keycuts.Common;
using keycuts.GUI.Mvvm;

namespace keycuts.GUI.ViewModels
{
    /// <summary>A row in the Run box: a keycut that matches, or the "Create “name”…" row when none does.</summary>
    public sealed class RunBoxRow
    {
        /// <param name="startsNotRun">The first keycut never run, after the ones that have been: a line is drawn above it.</param>
        public RunBoxRow(Keycut keycut, bool startsNotRun = false)
        {
            Keycut = keycut;
            StartsNotRun = startsNotRun;
            Name = keycut.Name ?? "";
            Kind = keycut.Kind;
            Target = keycut.Target ?? "";
            RunsText = keycut.Runs switch
            {
                null => "",
                1 => "1 run",
                int runs => runs + " runs"
            };
        }

        private RunBoxRow(string name)
        {
            Name = "Create “" + name + "”…";
            Target = "Opens the creator with the name filled in";
            RunsText = "";
            IsCreate = true;
        }

        /// <summary>The keycut it runs; null for the Create row.</summary>
        public Keycut? Keycut { get; }

        public string Name { get; }

        public KeycutKind Kind { get; }

        public string Target { get; }

        public string RunsText { get; }

        public bool IsCreate { get; }

        /// <summary>The line above the row is part of it, not an item, so Up, Down and a screen reader's count don't see it (#337).</summary>
        public bool StartsNotRun { get; }

        public bool IsKeycut
        {
            get { return !IsCreate; }
        }

        /// <summary>What a screen reader reads for the row: "gmail, URL, https://mail.google.com, 42 runs".</summary>
        public string AutomationName
        {
            get
            {
                return IsCreate ? Name : string.Join(", ", new[] { Name, Controls.TypeBadge.GetLabel(Kind), Target, RunsText }.Where(part => part.Length > 0));
            }
        }

        public static RunBoxRow Create(string name)
        {
            return new RunBoxRow(name);
        }
    }

    /// <summary>
    /// The Run box (Phase 6.4, docs/styleguide.md, The Run box): type a keycut's name, Return runs it. The
    /// suggestions are <see cref="RunBoxMatcher"/>'s, all of them, <see cref="VisibleRows"/> showing and the rest scrolled to
    /// (#337). While nothing is typed they are the keycuts that have been run, the latest first (#332), then the others by name;
    /// a name that matches nothing offers to create it. Tab completes the name to the selected row's; Esc closes.
    /// </summary>
    public class RunBoxViewModel : ObservableObject
    {
        /// <summary>How many rows show at once (<c>RunBoxRowsHeight</c>), and what Page Up and Page Down move by.</summary>
        public const int VisibleRows = 5;

        private readonly Action<Keycut, string> run;

        private readonly Action<string> create;

        private readonly Action close;

        private IReadOnlyList<Keycut> keycuts = Array.Empty<Keycut>();

        private string text = string.Empty;

        private int selectedIndex = -1;

        private bool isExpanded;

        /// <summary>Up or Down moved the selection since the text last changed, so new keycuts must not move it.</summary>
        private bool moved;

        /// <param name="run">Runs a keycut with the arguments typed after its name, "" for none (the app: <see cref="IDesktop.RunKeycut"/>, so its own lines count the run; #361).</param>
        /// <param name="create">Opens the creator with the name filled in.</param>
        /// <param name="close">Hides the box; the app gives the focus back to the app that had it.</param>
        public RunBoxViewModel(Action<Keycut, string> run, Action<string> create, Action close)
        {
            this.run = run ?? throw new ArgumentNullException(nameof(run));
            this.create = create ?? throw new ArgumentNullException(nameof(create));
            this.close = close ?? throw new ArgumentNullException(nameof(close));
        }

        /// <summary>Replaced as a whole, so a long list is one change to the list box, not one per row.</summary>
        public IReadOnlyList<RunBoxRow> Rows { get; private set; } = Array.Empty<RunBoxRow>();

        /// <summary>
        /// The keycuts to match, as the Manager loads them (run counts included). A new list keeps what was typed, and a row
        /// chosen with Up or Down while it is still listed: the list is loaded after the box opens, and Return must not run another.
        /// </summary>
        public IReadOnlyList<Keycut> Keycuts
        {
            get { return keycuts; }
            set
            {
                var chosen = moved ? Selected?.Keycut?.Name : null;
                keycuts = value ?? Array.Empty<Keycut>();
                OnPropertyChanged(nameof(CountText));
                Refresh(chosen);
            }
        }

        /// <summary>At the end of the hint line: how many keycuts there are in all, whatever is typed (#337).</summary>
        public string CountText
        {
            get { return keycuts.Count == 1 ? "1 keycut" : keycuts.Count + " keycuts"; }
        }

        public string Text
        {
            get { return text; }
            set
            {
                if (SetProperty(ref text, value ?? string.Empty))
                {
                    moved = false;
                    OnPropertyChanged(nameof(Name));
                    OnPropertyChanged(nameof(Arguments));

                    // Typing opens the rows, and clearing the box closes them again (#362)
                    SetExpanded(text.Length > 0);
                    Refresh();
                }
            }
        }

        public int SelectedIndex
        {
            get { return selectedIndex; }
            set
            {
                if (SetProperty(ref selectedIndex, value))
                {
                    OnPropertyChanged(nameof(Selected));
                    OnPropertyChanged(nameof(Completion));
                }
            }
        }

        public RunBoxRow? Selected
        {
            get { return selectedIndex >= 0 && selectedIndex < Rows.Count ? Rows[selectedIndex] : null; }
        }

        public bool HasRows
        {
            get { return Rows.Count > 0; }
        }

        /// <summary>
        /// Whether the box shows its rows: it opens as the input row alone, and typing, Return, Tab or Down open it (#362). Clearing
        /// the text closes it again.
        /// </summary>
        public bool IsExpanded
        {
            get { return isExpanded; }
        }

        /// <summary>The rows and the hint line show: expanded, with something to list.</summary>
        public bool ShowsRows
        {
            get { return isExpanded && Rows.Count > 0; }
        }

        /// <summary>What is typed up to the first space: the keycut's name, which is all that is matched (#361). Leading spaces are ignored.</summary>
        public string Name
        {
            get
            {
                var typed = text.TrimStart();
                var end = typed.IndexOfAny(Whitespace);
                return end < 0 ? typed : typed.Substring(0, end);
            }
        }

        /// <summary>What is typed after the name, trimmed and as typed (quotes kept: the desktop splits them like a shell); handed to the keycut (#361).</summary>
        public string Arguments
        {
            get { return text.TrimStart().Substring(Name.Length).Trim(); }
        }

        private static readonly char[] Whitespace = { ' ', '\t' };

        /// <summary>True once something has been typed after the name's space, so the name is no longer being completed.</summary>
        private bool HasArgumentsPart
        {
            get { return text.TrimStart().Length > Name.Length; }
        }

        public bool OffersCreate
        {
            get { return Rows.Count == 1 && Rows[0].IsCreate; }
        }

        /// <summary>The hint line's word after Return: what Return does now.</summary>
        public string ReturnHint
        {
            get { return OffersCreate ? " create" : " run"; }
        }

        /// <summary>The rest of the selected keycut's name after what was typed, shown in gray after the caret, which Tab takes.</summary>
        public string Completion
        {
            get
            {
                var name = Selected is { IsKeycut: true } row ? row.Name : "";
                if (HasArgumentsPart)
                {
                    return "";
                }

                var typed = Name;
                return typed.Length > 0 && name.Length > typed.Length && name.StartsWith(typed, StringComparison.OrdinalIgnoreCase) ? name.Substring(typed.Length) : "";
            }
        }

        /// <summary>Opening the box: nothing typed, with the keycuts it last had, ready when it expands (#332); a fresh list follows. It opens collapsed (#362).</summary>
        public void Reset()
        {
            text = string.Empty;
            moved = false;
            isExpanded = false;
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Arguments));
            Refresh();
        }

        /// <summary>Up and Down, Page Up and Page Down: the selection moves and stops at either end. With no row selected only down does, to the first.</summary>
        public void Move(int by)
        {
            if (!isExpanded)
            {
                // The first Down only opens the rows (#362)
                if (by > 0)
                {
                    Expand();
                }

                return;
            }

            if (Rows.Count == 0 || (selectedIndex < 0 && by < 0))
            {
                return;
            }

            moved = true;
            SelectedIndex = selectedIndex < 0 ? 0 : Math.Clamp(selectedIndex + by, 0, Rows.Count - 1);
        }

        /// <summary>Opens the rows (#362).</summary>
        public void Expand()
        {
            SetExpanded(true);
        }

        /// <summary>
        /// Tab: the name becomes the selected keycut's, and what was typed after it stays (#361). False when there is nothing to
        /// complete; in the closed box Tab only opens the rows (#362).
        /// </summary>
        public bool Complete()
        {
            if (!isExpanded)
            {
                Expand();
                return false;
            }

            if (Selected is not { IsKeycut: true } row || string.Equals(row.Name, Name, StringComparison.Ordinal))
            {
                return false;
            }

            Text = row.Name + text.TrimStart().Substring(Name.Length);
            return true;
        }

        /// <summary>Return: runs the selected keycut, or opens the creator for a new name, then closes. Nothing without a row.</summary>
        public void Accept()
        {
            if (!isExpanded)
            {
                // In the closed box Return only opens the rows (#362)
                Expand();
                return;
            }

            if (Selected is not { } row)
            {
                return;
            }

            close();
            if (row.Keycut is { } keycut)
            {
                run(keycut, Arguments);
                CountRun(keycut);
            }
            else
            {
                create(Name);
            }
        }

        /// <summary>Esc, or a click elsewhere.</summary>
        public void Close()
        {
            close();
        }

        /// <summary>
        /// The run as its own lines will count it, so the keycut is first when the box opens again, before that list is loaded.
        /// One without those lines has no record to be in.
        /// </summary>
        private void CountRun(Keycut ran)
        {
            if (ran.CountsRuns)
            {
                keycuts = keycuts
                    .Select(keycut => ReferenceEquals(keycut, ran) ? keycut with { Runs = (keycut.Runs ?? 0) + 1, LastRun = DateTime.Now } : keycut)
                    .ToList();
            }
        }

        private void SetExpanded(bool value)
        {
            if (isExpanded != value)
            {
                isExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
                OnPropertyChanged(nameof(ShowsRows));
            }
        }

        /// <param name="chosen">The name of the keycut to select; without one, or when it isn't listed, the first row, or none
        /// while nothing is typed and nothing has been run: the first by name isn't one the user chose before (#337).</param>
        private void Refresh(string? chosen = null)
        {
            var typed = Name;
            var rows = new List<RunBoxRow>();
            var first = 0;

            if (typed.Length > 0)
            {
                rows.AddRange(RunBoxMatcher.Find(keycuts, typed).Select(match => new RunBoxRow(match.Keycut)));
                if (rows.Count == 0)
                {
                    rows.Add(RunBoxRow.Create(typed));
                }
            }
            else
            {
                rows.AddRange(RunBoxMatcher.Recent(keycuts).Select(keycut => new RunBoxRow(keycut)));
                var recent = rows.Count;
                first = recent > 0 ? 0 : -1;
                rows.AddRange(RunBoxMatcher.NotRun(keycuts).Select((keycut, index) => new RunBoxRow(keycut, recent > 0 && index == 0)));
            }

            // The list box answers a new list by writing -1 to SelectedIndex, so the selection is set after it
            Rows = rows;
            OnPropertyChanged(nameof(Rows));

            var kept = chosen == null ? -1 : rows.FindIndex(row => string.Equals(row.Keycut?.Name, chosen, StringComparison.OrdinalIgnoreCase));
            selectedIndex = kept >= 0 ? kept : rows.Count > 0 ? first : -1;
            OnPropertyChanged(nameof(SelectedIndex));
            OnPropertyChanged(nameof(Selected));
            OnPropertyChanged(nameof(HasRows));
            OnPropertyChanged(nameof(ShowsRows));
            OnPropertyChanged(nameof(OffersCreate));
            OnPropertyChanged(nameof(ReturnHint));
            OnPropertyChanged(nameof(Completion));
        }
    }
}

using FlickSnap.Localization;
using FlickSnap.UI.Helpers;
using FlickSnap.VideoSDK.Editing;
using FlickSnap.VideoSDK.Model;

namespace FlickSnap.UI.VideoEditor.Inspector
{
    // The "use this style for new …" row: saves the selected item's look as the one new items of
    // its kind start with (see ItemStyle), and resets it back to the built-in look.
    public sealed partial class SelectedItemViewModel
    {
        private NewItemStyleStore _styleStore;
        private ItemStyleKind? _styleKind;
        private bool _styleIsDefault;
        private bool _styleHasDefault;
        private RelayCommand _commandSaveStyleDefault;
        private RelayCommand _commandResetStyleDefault;

        /// <summary>Where saved styles live. Assigned by the window; null (the tests' default)
        /// hides the row.</summary>
        public NewItemStyleStore StyleStore
        {
            get => _styleStore;
            set
            {
                if (ReferenceEquals(_styleStore, value))
                    return;

                if (_styleStore != null)
                    _styleStore.Changed -= StyleStore_Changed;
                _styleStore = value;
                if (_styleStore != null)
                    _styleStore.Changed += StyleStore_Changed;

                RefreshStyleDefault();
            }
        }

        /// <summary>A text, text box, shape or obscure box is the sole selection.</summary>
        public bool ShowStyleDefault => _styleStore != null && _styleKind != null;

        public string StyleDefaultSaveLabel => _styleKind is { } kind ? Loc.T("Video_StyleDefaultSave_" + kind) : "";

        public string StyleDefaultCurrentText => _styleKind is { } kind ? Loc.T("Video_StyleDefaultCurrent_" + kind) : "";

        /// <summary>New items of this kind already start looking like the selection.</summary>
        public bool StyleIsDefault => _styleIsDefault;

        public bool CanSaveStyleDefault => !_styleIsDefault;

        /// <summary>A saved style exists for the selection's kind, so there is something to reset.</summary>
        public bool CanResetStyleDefault => _styleHasDefault;

        public RelayCommand CommandSaveStyleDefault => _commandSaveStyleDefault ??= new RelayCommand
        {
            Executed = _ => SaveStyleDefault(),
        };

        public RelayCommand CommandResetStyleDefault => _commandResetStyleDefault ??= new RelayCommand
        {
            Executed = _ =>
            {
                if (_styleKind is { } kind)
                    _styleStore?.Reset(kind);
            },
        };

        private void SaveStyleDefault()
        {
            var item = SelectedItem;
            if (_styleStore == null || item == null)
                return;

            _styleStore.Save(ItemStyle.Capture(item, _session?.Project?.Output));
        }

        private void StyleStore_Changed(object sender, System.EventArgs e) => RefreshStyleDefault();

        /// <summary>Re-reads the row for the current selection. Runs on every project change, the
        /// inspector's own edits included, so the "already the default" note follows the dials.</summary>
        private void RefreshStyleDefault()
        {
            var item = SelectedItem;
            var kind = _styleStore != null ? ItemStyle.KindOf(item) : null;
            var saved = kind is { } k ? _styleStore.Get(k) : null;

            var isDefault = false;
            if (saved != null)
            {
                // compare in this project's sizes: the saved style is scaled to the output it is
                // applied in, so it is the look a new item here would get
                var output = _session?.Project?.Output;
                var probe = item.Clone();
                saved.ApplyTo(probe, output);
                isDefault = ItemStyle.Capture(probe, output).ToJson() == ItemStyle.Capture(item, output).ToJson();
            }

            Set(ref _styleKind, kind, nameof(ShowStyleDefault),
                nameof(StyleDefaultSaveLabel), nameof(StyleDefaultCurrentText));
            Set(ref _styleIsDefault, isDefault, nameof(StyleIsDefault), nameof(CanSaveStyleDefault));
            Set(ref _styleHasDefault, saved != null, nameof(CanResetStyleDefault));
        }
    }
}

using System;
using System.Collections.Generic;
using FlickSnap.Config;
using FlickSnap.VideoSDK.Editing;

namespace FlickSnap.UI.VideoEditor
{
    /// <summary>
    /// The user's saved looks for new video editor items, kept in
    /// <see cref="SettingsVideoEditor.NewItemStyles"/>. The window hands <see cref="Get"/> to the
    /// session (<see cref="EditorSession.NewItemStyle"/>) and the inspector saves and resets
    /// through here.
    /// </summary>
    public sealed class NewItemStyleStore : IDisposable
    {
        private readonly SettingsVideoEditor _settings;
        private readonly Action _persist;

        /// <param name="persist">Writes the settings file; called after every change.</param>
        public NewItemStyleStore(SettingsVideoEditor settings, Action persist)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _persist = persist;
            _settings.PropertyChanged += Settings_PropertyChanged;
        }

        /// <summary>Raised after a style is saved or reset, by this store or by another window's
        /// over the same settings.</summary>
        public event EventHandler Changed;

        public void Dispose() => _settings.PropertyChanged -= Settings_PropertyChanged;

        private void Settings_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SettingsVideoEditor.NewItemStyles))
                Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>The saved style for <paramref name="kind"/>, or null for the built-in look.</summary>
        public ItemStyle Get(ItemStyleKind kind)
        {
            if (!_settings.NewItemStyles.TryGetValue(kind.ToString(), out var json))
                return null;

            // the inspector asks on every project change, drags included: parse each saved string once
            if (!_parsed.TryGetValue(kind, out var cached) || !ReferenceEquals(cached.Json, json))
                _parsed[kind] = cached = (json, ItemStyle.FromJson(json));
            return cached.Style;
        }

        private readonly Dictionary<ItemStyleKind, (string Json, ItemStyle Style)> _parsed = new();

        public bool Has(ItemStyleKind kind) => Get(kind) != null;

        public void Save(ItemStyle style)
        {
            if (style == null)
                return;

            Write(styles => styles[style.Kind.ToString()] = style.ToJson());
        }

        public void Reset(ItemStyleKind kind)
        {
            if (_settings.NewItemStyles.ContainsKey(kind.ToString()))
                Write(styles => styles.Remove(kind.ToString()));
        }

        private void Write(Action<Dictionary<string, string>> change)
        {
            var styles = new Dictionary<string, string>(_settings.NewItemStyles, StringComparer.OrdinalIgnoreCase);
            change(styles);
            _settings.NewItemStyles = styles; // raises Changed through PropertyChanged
            _persist?.Invoke();
        }
    }
}

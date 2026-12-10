using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace StoringWhat
{
    /// <summary>How an item type's amount is measured and written.</summary>
    internal enum AmountKind { Mass, Units, Calories }

    /// <summary>One item type stored in one building. Passed as the status item's data.</summary>
    internal sealed class StoredLine
    {
        public Tag tag;
        public string name;
        public AmountKind kind;
        public float amount;
        public float mass; // for sorting
        public string text;
        public Guid handle;

        // What `text` was last built from, so unchanged lines are not re-formatted.
        public float textAmount = float.NaN;
        public string textColor;
    }

    /// <summary>
    /// Lists a building's stored items as status items, one line per item type:
    /// "Algae: 300 kg". Status items are drawn on the hover info card (and in the info
    /// panel's status list) by the game itself, so Better Info Cards sees them like any other line.
    ///
    /// Each item type has its own status item (ID "StoringWhat_&lt;tag&gt;"), which lets Better Info
    /// Cards group buildings storing the same things and add their amounts together.
    /// </summary>
    public sealed class StoredItemsDisplay : KMonoBehaviour, ISim200ms
    {
        private const string Prefix = "zzzz_StoringWhat_";
        private const bool PerformanceLogEnabled = false;
        private const long BadPerformanceThresholdMs = 5;

        // ------------------------------------------------------------------ attaching

        /// <summary>Component type names of buildings whose job is storing things.</summary>
        private static readonly HashSet<string> StorageBuildingTypes = new HashSet<string>
        {
            "StorageLocker", "StorageLockerSmart", "Refrigerator", "RationBox",
            "Reservoir", "SmartReservoir", "ObjectDispenser", "StorageTile",
            "CargoBay", "CargoBayCluster", "ModularLaunchpadPort", "TreeFilterable",
        };

        private static readonly HashSet<string> SuitDeckTypes = new HashSet<string>
        {
            "SuitLocker", "AtmoSuitLocker", "LeadSuitLocker", "OxygenMaskLocker", "JetSuitLocker", "JetPackLocker",
            "SuitMarker", "AtmoSuitMarker", "LeadSuitMarker", "OxygenMaskMarker", "JetSuitMarker", "JetPackMarker",
        };

        private static FieldInfo showInUIField;
        private static bool resolved;

        /// <summary>Called for every building as it spawns.</summary>
        internal static void TryAttach(GameObject go)
        {
            try
            {
                if (go == null || go.GetComponent<Storage>() == null || go.GetComponent<KSelectable>() == null)
                    return;
                if (IsSuitDeck(go))
                    return;
                bool storageBuilding = IsStorageBuilding(go);
                if (!storageBuilding && StoringWhatOptions.Current.Scope != BuildingScope.AllWithStorage)
                    return;
                go.AddOrGet<StoredItemsDisplay>();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[StoringWhat] could not attach to " + go + ": " + e);
            }
        }

        private static bool IsStorageBuilding(GameObject go)
        {
            foreach (var c in go.GetComponents<Component>())
                if (c != null && StorageBuildingTypes.Contains(c.GetType().Name))
                    return true;
            return false;
        }

        private static bool IsSuitDeck(GameObject go)
        {
            foreach (var c in go.GetComponents<Component>())
                if (c != null && SuitDeckTypes.Contains(c.GetType().Name))
                    return true;
            return false;
        }

        private static bool IsMeteorBlasterBuilding(GameObject go)
        {
            if (go == null)
                return false;

            var prefabId = go.GetComponent<KPrefabID>();
            string tagName = prefabId != null ? prefabId.PrefabTag.Name : null;
            if (!string.IsNullOrEmpty(tagName) &&
                (tagName.IndexOf("MeteorBlaster", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 tagName.IndexOf("Blastshot", StringComparison.OrdinalIgnoreCase) >= 0))
                return true;

            string objectName = go.name;
            if (!string.IsNullOrEmpty(objectName) &&
                (objectName.IndexOf("MeteorBlaster", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 objectName.IndexOf("Blastshot", StringComparison.OrdinalIgnoreCase) >= 0))
                return true;

            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null)
                    continue;
                string componentTypeName = c.GetType().Name;
                if (componentTypeName.IndexOf("MeteorBlaster", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                if (componentTypeName.IndexOf("TargetSelection", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        /// <summary>Storage.showInUI: false for purely internal storages. Missing field = shown.</summary>
        private static bool ShownInUI(Storage s)
        {
            if (!resolved)
            {
                resolved = true;
                showInUIField = AccessTools.Field(typeof(Storage), "showInUI");
            }
            if (showInUIField == null) return true;
            try { return (bool)showInUIField.GetValue(s); }
            catch { return true; }
        }

        // ------------------------------------------------------------------ status items

        private static readonly Dictionary<Tag, StatusItem> itemStatuses = new Dictionary<Tag, StatusItem>();
        private static StatusItem moreStatus;

        private static StatusItem MakeStatus(string id)
        {
            var item = new StatusItem(id, "BUILDING", "", StatusItem.IconType.Info, NotificationType.Neutral,
                false, OverlayModes.None.ID, showWorldIcon: false);
            item.resolveStringCallback = (str, data) => (data as StoredLine)?.text ?? str;
            item.resolveTooltipCallback = (str, data) =>
            {
                var line = data as StoredLine;
                return line == null ? str : line.text + "\n\nWhat this building is holding right now.";
            };
            return item;
        }

        private static StatusItem StatusFor(StoredLine line)
        {
            if (!itemStatuses.TryGetValue(line.tag, out var item))
            {
                string id = Prefix + line.tag.Name;
                item = MakeStatus(id);
                itemStatuses[line.tag] = item;
                BetterInfoCardsCompat.RegisterItem(id, line.name, line.kind);
            }
            return item;
        }

        private static StatusItem MoreStatus => moreStatus ?? (moreStatus = MakeStatus(Prefix + "More"));

        internal static string FormatAmount(AmountKind kind, float amount)
        {
            switch (kind)
            {
                case AmountKind.Calories:
                    return CleanFormattedAmount(GameUtil.GetFormattedCalories(amount), roundMassWhenBraced: false);
                case AmountKind.Units:
                    return CleanFormattedAmount(GameUtil.GetFormattedUnits(amount), roundMassWhenBraced: false);
                default:
                    return CleanFormattedAmount(GameUtil.GetFormattedMass(amount), roundMassWhenBraced: true);
            }
        }

        private static string CleanFormattedAmount(string formatted, bool roundMassWhenBraced)
        {
            if (string.IsNullOrEmpty(formatted)) return formatted;

            bool hadBraces = formatted.IndexOf('{') >= 0 || formatted.IndexOf('}') >= 0;
            string cleaned = formatted.Replace("{", "").Replace("}", "");

            if (!roundMassWhenBraced || !hadBraces)
                return cleaned;

            int space = cleaned.IndexOf(' ');
            if (space <= 0) return cleaned;

            string numberPart = cleaned.Substring(0, space);
            string unitPart = cleaned.Substring(space);

            if (unitPart.Trim().Equals("kg", StringComparison.OrdinalIgnoreCase) &&
                float.TryParse(numberPart, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value))
            {
                return Mathf.Round(value).ToString("0", CultureInfo.InvariantCulture) + unitPart;
            }

            return cleaned;
        }

        private static readonly string[] UnitTypeTagNames =
        {
            "Booster", "Boosters",
            "IndustrialIngredient", "IndustrialProduct",
            "MedicalSupplies", "Medicine",
            "PowerBank", "PowerBanks",
            "Seed", "Seeds",
            "TechComponent", "TechComponents",
            "Clothing",
            "CritterEgg", "CreatureEgg", "Egg",
        };

        private static readonly string[] MassCategoryTagNames =
        {
            "Organic", "Liquifiable", "Solid", "Liquid", "Gas",
        };

        private static readonly string[] ForcedUnitPrefabNameTokens =
        {
            "OxygenMask", "AtmoSuit", "LeadSuit", "JetSuit", "JetPack",
        };

        private static readonly HashSet<Tag> unitTypeTags = new HashSet<Tag>();
        private static readonly HashSet<Tag> massCategoryTags = new HashSet<Tag>();
        private static bool unitTypeTagsResolved;

        private static bool IsExplicitUnitType(KPrefabID id)
        {
            if (id == null) return false;
            EnsureUnitTypeTags();

            // Category first: if the item is in a mass-oriented category (for example Organic),
            // treat it as mass even if it also has an extra unit-related tag.
            foreach (var massTag in massCategoryTags)
                if (id.HasTag(massTag))
                    return false;

            foreach (var unitTag in unitTypeTags)
                if (id.HasTag(unitTag))
                    return true;
            return false;
        }

        private static void EnsureUnitTypeTags()
        {
            if (unitTypeTagsResolved) return;
            unitTypeTagsResolved = true;

            var gameTagsType = typeof(GameTags);

            foreach (var tagName in MassCategoryTagNames)
            {
                massCategoryTags.Add(new Tag(tagName));
                var field = AccessTools.Field(gameTagsType, tagName);
                if (field == null || field.FieldType != typeof(Tag))
                    continue;
                try { massCategoryTags.Add((Tag)field.GetValue(null)); }
                catch { }
            }

            foreach (var tagName in UnitTypeTagNames)
            {
                unitTypeTags.Add(new Tag(tagName));
                var field = AccessTools.Field(gameTagsType, tagName);
                if (field == null || field.FieldType != typeof(Tag))
                    continue;
                try { unitTypeTags.Add((Tag)field.GetValue(null)); }
                catch { }
            }
        }

        internal static string FormatLine(string name, AmountKind kind, float amount)
        {
            return FormatLine(name, kind, amount, CurrentColor(StoringWhatOptions.Current.ItemTextColor));
        }

        private static string FormatLine(string name, AmountKind kind, float amount, string color)
        {
            return "<color=#" + color + ">" + name + ": " + FormatAmount(kind, amount) + "</color>";
        }

        private static string lastRawColor;
        private static string lastNormalizedColor;

        /// <summary>Normalized color, cached so the same option string yields the same instance.</summary>
        private static string CurrentColor(string raw)
        {
            if (lastNormalizedColor == null || !string.Equals(raw, lastRawColor, StringComparison.Ordinal))
            {
                lastRawColor = raw;
                lastNormalizedColor = NormalizeColor(raw);
            }
            return lastNormalizedColor;
        }

        private static string NormalizeColor(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "A8B0BC";
            string s = raw.Trim();
            if (s.Length > 0 && s[0] == '#') s = s.Substring(1);

            var hex = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') ||
                    (c >= 'a' && c <= 'f') ||
                    (c >= 'A' && c <= 'F');
                if (ok) hex.Append(c);
            }

            if (hex.Length != 6 && hex.Length != 8) return "A8B0BC";
            return hex.ToString().ToUpperInvariant();
        }

        private static readonly string[] FilterMemberNames =
        {
            "selectedTag", "selectedTags", "SelectedTag", "SelectedTags",
            "filterTag", "filterTags", "FilterTag", "FilterTags",
            "storageFilters", "StorageFilters", "filters", "Filters",
            "acceptedTagSet", "AcceptedTagSet", "acceptedTags", "AcceptedTags",
        };

        private sealed class FilterTypeReaders
        {
            public FieldInfo[] namedFields;
            public PropertyInfo[] namedProperties;
            public FieldInfo[] selectionFields;
            public PropertyInfo[] selectionProperties;
            public MethodInfo[] selectionMethods;
        }

        private static readonly Dictionary<Type, FilterTypeReaders> filterTypeReadersCache = new Dictionary<Type, FilterTypeReaders>();

        private static bool IsFilterSelectionName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            if (n.IndexOf("accept", StringComparison.Ordinal) >= 0) return false;
            if (n.IndexOf("allow", StringComparison.Ordinal) >= 0) return false;
            if (n.IndexOf("candidate", StringComparison.Ordinal) >= 0) return false;
            if (n.IndexOf("target", StringComparison.Ordinal) >= 0) return false;
            if (n.IndexOf("meteor", StringComparison.Ordinal) >= 0) return false;
            return n.IndexOf("select", StringComparison.Ordinal) >= 0 || n.IndexOf("filter", StringComparison.Ordinal) >= 0;
        }

        private static StoredLine CreateLine(Tag tag, GameObject source, KPrefabID sourceId)
        {
            var prefab = source ?? Assets.GetPrefab(tag);
            var id = sourceId ?? (prefab != null ? prefab.GetComponent<KPrefabID>() : null);
            return new StoredLine
            {
                tag = tag,
                name = TryGetName(prefab, tag),
                kind = ResolveKind(prefab, id),
            };
        }

        private static string TryGetName(GameObject source, Tag fallback)
        {
            if (source != null)
            {
                try { return STRINGS.UI.StripLinkFormatting(source.GetProperName()); }
                catch { }
            }
            return fallback.Name;
        }

        private static AmountKind ResolveKind(GameObject source, KPrefabID id)
        {
            if (source != null && source.GetComponent<Edible>() != null)
                return AmountKind.Calories;
            if (IsForcedUnitTypeItem(source, id))
                return AmountKind.Units;
            if (id != null && IsExplicitUnitType(id))
                return AmountKind.Units;
            return AmountKind.Mass;
        }

        private static bool IsForcedUnitTypeItem(GameObject source, KPrefabID id)
        {
            string prefabTagName = id != null ? id.PrefabTag.Name : null;
            if (!string.IsNullOrEmpty(prefabTagName))
                for (int i = 0; i < ForcedUnitPrefabNameTokens.Length; i++)
                    if (prefabTagName.IndexOf(ForcedUnitPrefabNameTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;

            string objectName = source != null ? source.name : null;
            if (string.IsNullOrEmpty(objectName))
                return false;

            for (int i = 0; i < ForcedUnitPrefabNameTokens.Length; i++)
                if (objectName.IndexOf(ForcedUnitPrefabNameTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

            return false;
        }

        private static bool IsDisplayableFilterTag(Tag tag)
        {
            if (string.IsNullOrEmpty(tag.Name))
                return false;

            string n = tag.Name;
            if (n.Equals("Standard", StringComparison.OrdinalIgnoreCase))
                return false;
            if (n.Equals("Untagged", StringComparison.OrdinalIgnoreCase))
                return false;
            if (n.Equals("All", StringComparison.OrdinalIgnoreCase))
                return false;
            if (n.StartsWith("All ", StringComparison.OrdinalIgnoreCase) &&
                n.IndexOf("Standard", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (n.Equals("Liquifiable", StringComparison.OrdinalIgnoreCase))
                return false;
            if (n.Equals("Solid", StringComparison.OrdinalIgnoreCase))
                return false;
            if (n.Equals("Liquid", StringComparison.OrdinalIgnoreCase))
                return false;
            if (n.Equals("Gas", StringComparison.OrdinalIgnoreCase))
                return false;

            var prefab = Assets.GetPrefab(tag);
            if (prefab == null)
                return false;
            if (prefab.GetComponent<Pickupable>() == null)
                return false;

            return true;
        }

        private void CollectAllowedFilteredTags(HashSet<Tag> allowed)
        {
            foreach (var tag in EnumerateAllowedFilteredTags())
            {
                if (!IsDisplayableFilterTag(tag))
                    continue;
                if (!allowed.Add(tag) || lines.ContainsKey(tag))
                    continue;
                lines[tag] = CreateLine(tag, null, null);
            }
        }

        private string BuildFilterSignature()
        {
            var tags = new List<string>();
            foreach (var tag in EnumerateAllowedFilteredTags())
            {
                if (!IsDisplayableFilterTag(tag) || string.IsNullOrEmpty(tag.Name))
                    continue;
                tags.Add(tag.Name);
            }

            if (tags.Count == 0)
                return string.Empty;

            tags.Sort(StringComparer.Ordinal);
            var sb = new StringBuilder();
            string previous = null;
            foreach (var name in tags)
            {
                if (string.Equals(name, previous, StringComparison.Ordinal))
                    continue;
                if (sb.Length > 0)
                    sb.Append('|');
                sb.Append(name);
                previous = name;
            }
            return sb.ToString();
        }

        private IEnumerable<Tag> EnumerateAllowedFilteredTags()
        {
            EnsureFilterComponents();
            foreach (var component in filterComponents)
            {
                if (component == null)
                    continue;

                foreach (var tag in ExtractFilterTags(component))
                    yield return tag;
            }
        }

        private void EnsureFilterComponents()
        {
            if (filterComponentsResolved)
                return;

            filterComponentsResolved = true;
            filterComponents.Clear();
            foreach (var component in GetComponentsInChildren<Component>(true))
            {
                if (component == null)
                    continue;

                string componentTypeName = component.GetType().Name;
                if (componentTypeName.IndexOf("Filter", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (componentTypeName.IndexOf("Target", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                filterComponents.Add(component);
            }
        }

        private static FilterTypeReaders GetFilterTypeReaders(Type type)
        {
            if (filterTypeReadersCache.TryGetValue(type, out var cached))
                return cached;

            var readers = new FilterTypeReaders();
            var namedFields = new List<FieldInfo>();
            var namedProperties = new List<PropertyInfo>();
            var selectionFields = new List<FieldInfo>();
            var selectionProperties = new List<PropertyInfo>();
            var selectionMethods = new List<MethodInfo>();

            foreach (var name in FilterMemberNames)
            {
                var field = AccessTools.Field(type, name);
                if (field != null)
                    namedFields.Add(field);

                var property = AccessTools.Property(type, name);
                if (property != null && property.GetIndexParameters().Length == 0)
                    namedProperties.Add(property);
            }

            foreach (var field in AccessTools.GetDeclaredFields(type))
            {
                if (IsFilterSelectionName(field.Name))
                    selectionFields.Add(field);
            }

            foreach (var property in AccessTools.GetDeclaredProperties(type))
            {
                if (IsFilterSelectionName(property.Name) && property.GetIndexParameters().Length == 0)
                    selectionProperties.Add(property);
            }

            foreach (var method in AccessTools.GetDeclaredMethods(type))
            {
                if (IsFilterSelectionName(method.Name) && method.GetParameters().Length == 0)
                    selectionMethods.Add(method);
            }

            readers.namedFields = namedFields.ToArray();
            readers.namedProperties = namedProperties.ToArray();
            readers.selectionFields = selectionFields.ToArray();
            readers.selectionProperties = selectionProperties.ToArray();
            readers.selectionMethods = selectionMethods.ToArray();
            filterTypeReadersCache[type] = readers;
            return readers;
        }

        private static IEnumerable<Tag> ExtractFilterTags(object source)
        {
            if (source == null)
                yield break;

            var readers = GetFilterTypeReaders(source.GetType());

            foreach (var field in readers.namedFields)
                foreach (var tag in UnpackSelectedTags(field.GetValue(source)))
                    yield return tag;

            foreach (var property in readers.namedProperties)
            {
                object value = null;
                try { value = property.GetValue(source, null); }
                catch { }
                foreach (var tag in UnpackSelectedTags(value))
                    yield return tag;
            }

            foreach (var field in readers.selectionFields)
                foreach (var tag in UnpackSelectedTags(field.GetValue(source)))
                    yield return tag;

            foreach (var property in readers.selectionProperties)
            {
                object value = null;
                try { value = property.GetValue(source, null); }
                catch { }
                foreach (var tag in UnpackSelectedTags(value))
                    yield return tag;
            }

            foreach (var method in readers.selectionMethods)
            {
                object value = null;
                try { value = method.Invoke(source, null); }
                catch { }
                foreach (var tag in UnpackSelectedTags(value))
                    yield return tag;
            }
        }

        private static IEnumerable<Tag> UnpackSelectedTags(object value)
        {
            if (value == null)
                yield break;

            if (value is Tag single)
            {
                yield return single;
                yield break;
            }

            if (value is string singleName && !string.IsNullOrEmpty(singleName))
            {
                yield return new Tag(singleName);
                yield break;
            }

            var enumerable = value as IEnumerable;
            if (enumerable == null)
            {
                foreach (var tag in UnpackTagLike(value))
                    yield return tag;
                yield break;
            }

            foreach (var entry in enumerable)
            {
                if (entry is Tag tag)
                {
                    yield return tag;
                    continue;
                }
                if (entry is string name && !string.IsNullOrEmpty(name))
                {
                    yield return new Tag(name);
                    continue;
                }

                if (TryReadSelected(entry, out bool selected) && !selected)
                    continue;

                foreach (var unpacked in UnpackTagLike(entry))
                    yield return unpacked;
            }
        }

        private static readonly string[] SelectedMemberNames = { "selected", "Selected", "isSelected", "IsSelected", "value", "Value" };
        private static readonly string[] TagMemberNames = { "tag", "Tag", "selectedTag", "SelectedTag", "key", "Key" };

        /// <summary>First field and first index-free property found among a list of member names.</summary>
        private struct MemberReaders
        {
            public FieldInfo field;
            public PropertyInfo property;
        }

        private static readonly Dictionary<Type, MemberReaders> selectedReadersCache = new Dictionary<Type, MemberReaders>();
        private static readonly Dictionary<Type, MemberReaders> tagReadersCache = new Dictionary<Type, MemberReaders>();

        private static MemberReaders GetMemberReaders(Dictionary<Type, MemberReaders> cache, Type type, string[] names)
        {
            if (cache.TryGetValue(type, out var readers))
                return readers;

            foreach (var name in names)
                if ((readers.field = AccessTools.Field(type, name)) != null)
                    break;
            foreach (var name in names)
                if ((readers.property = AccessTools.Property(type, name)) != null)
                    break;
            if (readers.property != null && readers.property.GetIndexParameters().Length != 0)
                readers.property = null;

            cache[type] = readers;
            return readers;
        }

        private static bool TryReadSelected(object value, out bool selected)
        {
            selected = false;
            if (value == null)
                return false;

            var readers = GetMemberReaders(selectedReadersCache, value.GetType(), SelectedMemberNames);
            var field = readers.field;
            if (field != null && field.FieldType == typeof(bool))
            {
                selected = (bool)field.GetValue(value);
                return true;
            }

            var property = readers.property;
            if (property != null && property.PropertyType == typeof(bool))
            {
                try
                {
                    selected = (bool)property.GetValue(value, null);
                    return true;
                }
                catch { }
            }
            return false;
        }

        private static IEnumerable<Tag> UnpackTagLike(object value)
        {
            if (value == null)
                yield break;

            var readers = GetMemberReaders(tagReadersCache, value.GetType(), TagMemberNames);
            var tagField = readers.field;
            if (tagField != null)
            {
                foreach (var tag in UnpackSelectedTags(tagField.GetValue(value)))
                    yield return tag;
            }

            var tagProperty = readers.property;
            if (tagProperty != null)
            {
                object tagValue = null;
                try { tagValue = tagProperty.GetValue(value, null); }
                catch { }
                foreach (var tag in UnpackSelectedTags(tagValue))
                    yield return tag;
            }
        }

        // ------------------------------------------------------------------ per building

        private struct ItemComponentCacheEntry
        {
            public KPrefabID id;
            public PrimaryElement pe;
            public Edible edible;
        }

        private Storage[] storages;
        private KSelectable selectable;
        private bool dirty = true;
        private int ticks;
        private bool filterTagsDirty = true;
        private string filterSignature;
        private bool suppressFilterStatusTags;
        private bool filterComponentsResolved;
        private readonly HashSet<Tag> allowedFilteredTags = new HashSet<Tag>();
        private readonly List<Component> filterComponents = new List<Component>();

        // Lines currently shown, in display order.
        private readonly List<StoredLine> shown = new List<StoredLine>();
        private readonly StoredLine extra = new StoredLine(); // "+N more"
        private StatusItem extraStatus;

        // Every item type this building has held (one line object each, reused), and this refresh's result.
        private readonly Dictionary<Tag, StoredLine> lines = new Dictionary<Tag, StoredLine>();
        private readonly List<StoredLine> sorted = new List<StoredLine>();
        private readonly Dictionary<int, ItemComponentCacheEntry> itemComponentCache = new Dictionary<int, ItemComponentCacheEntry>();

        protected override void OnSpawn()
        {
            base.OnSpawn();
            selectable = GetComponent<KSelectable>();
            suppressFilterStatusTags = IsMeteorBlasterBuilding(gameObject);
            filterComponentsResolved = false;
            var all = GetComponents<Storage>();
            var visible = new List<Storage>();
            foreach (var s in all)
                if (s != null && ShownInUI(s)) visible.Add(s);
            storages = visible.Count > 0 ? visible.ToArray() : all;
            Subscribe((int)GameHashes.OnStorageChange, OnStorageChange);
            Refresh();
        }

        private void OnStorageChange(object _)
        {
            dirty = true;
        }

        // Visible world rectangle (with a 5% margin), computed once per frame for all buildings.
        private static int viewFrame = -1;
        private static Camera viewCamera;
        private static bool viewOrthographic;
        private static float viewMinX, viewMinY, viewMaxX, viewMaxY;

        private static void UpdateView()
        {
            int frame = Time.frameCount;
            if (frame == viewFrame)
                return;
            viewFrame = frame;

            viewCamera = Camera.main;
            viewOrthographic = viewCamera != null && viewCamera.orthographic;
            if (!viewOrthographic)
                return;

            Vector3 a = viewCamera.ViewportToWorldPoint(new Vector3(-0.05f, -0.05f, 0f));
            Vector3 b = viewCamera.ViewportToWorldPoint(new Vector3(1.05f, 1.05f, 0f));
            viewMinX = Mathf.Min(a.x, b.x); viewMaxX = Mathf.Max(a.x, b.x);
            viewMinY = Mathf.Min(a.y, b.y); viewMaxY = Mathf.Max(a.y, b.y);
        }

        private bool IsInCurrentView()
        {
            if (selectable != null && selectable.IsSelected)
                return true;

            UpdateView();
            var cam = viewCamera;
            if (cam == null)
                return true;

            Vector3 pos = transform.position;
            if (viewOrthographic)
                return pos.x >= viewMinX && pos.x <= viewMaxX && pos.y >= viewMinY && pos.y <= viewMaxY;

            Vector3 viewport = cam.WorldToViewportPoint(pos);
            return viewport.z > 0f &&
                viewport.x >= -0.05f && viewport.x <= 1.05f &&
                viewport.y >= -0.05f && viewport.y <= 1.05f;
        }

        public void Sim200ms(float dt)
        {
            int intervalTicks = Mathf.Clamp(StoringWhatOptions.Current.RefreshIntervalSeconds, 1, 10) * 5;
            if (!dirty && ++ticks < intervalTicks)
                return;

            if (!IsInCurrentView())
                return;

            if (!suppressFilterStatusTags && StoringWhatOptions.Current.ShowFilters && selectable != null && selectable.IsSelected)
            {
                string signature = BuildFilterSignature();
                if (!string.Equals(signature, filterSignature, StringComparison.Ordinal))
                {
                    filterSignature = signature;
                    filterTagsDirty = true;
                    dirty = true;
                }
            }

            Refresh();
        }

        private void Refresh()
        {
            dirty = false;
            ticks = 0;
            if (selectable == null || storages == null) return;

            var stopwatch = PerformanceLogEnabled ? System.Diagnostics.Stopwatch.StartNew() : null;
            try
            {
                Collect();
                Show();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[StoringWhat] refresh failed on " + gameObject.name + ": " + e);
            }
            finally
            {
                if (stopwatch != null)
                {
                    stopwatch.Stop();
                    bool isBad = stopwatch.ElapsedMilliseconds >= BadPerformanceThresholdMs;
                    Debug.Log("[StoringWhat] refresh " + (isBad ? "BAD" : "GOOD") + " on " + gameObject.name + " took " + stopwatch.ElapsedMilliseconds + "ms (threshold " + BadPerformanceThresholdMs + "ms)");
                }
            }
        }

        /// <summary>Add up every stored item by type into <see cref="sorted"/>, most mass first.</summary>
        private void Collect()
        {
            foreach (var line in lines.Values) { line.amount = 0f; line.mass = 0f; }

            int itemCount = 0;
            foreach (var storage in storages)
            {
                if (storage == null || storage.items == null) continue;
                foreach (var item in storage.items)
                {
                    if (item == null) continue;
                    itemCount++;

                    int itemId = item.GetInstanceID();
                    if (!itemComponentCache.TryGetValue(itemId, out var cache) || cache.id == null || cache.pe == null)
                    {
                        cache.id = item.GetComponent<KPrefabID>();
                        cache.pe = item.GetComponent<PrimaryElement>();
                        cache.edible = null;
                        itemComponentCache[itemId] = cache;
                    }

                    if (cache.id == null || cache.pe == null)
                    {
                        itemComponentCache.Remove(itemId);
                        continue;
                    }

                    Tag tag = cache.id.PrefabTag;

                    if (!lines.TryGetValue(tag, out var line))
                    {
                        line = CreateLine(tag, item, cache.id);
                        lines[tag] = line;
                    }

                    switch (line.kind)
                    {
                        case AmountKind.Calories:
                            if (cache.edible == null)
                            {
                                cache.edible = item.GetComponent<Edible>();
                                itemComponentCache[itemId] = cache;
                            }
                            if (cache.edible != null) line.amount += cache.edible.Calories;
                            break;
                        case AmountKind.Units: line.amount += cache.pe.Units; break;
                        default: line.amount += cache.pe.Mass; break;
                    }
                    line.mass += cache.pe.Mass;
                }
            }

            // Drop entries of items that have left; the ones still here are re-cached next refresh.
            if (itemComponentCache.Count > itemCount * 2 + 64)
                itemComponentCache.Clear();

            if (!suppressFilterStatusTags && StoringWhatOptions.Current.ShowFilters)
            {
                if (filterTagsDirty)
                {
                    allowedFilteredTags.Clear();
                    CollectAllowedFilteredTags(allowedFilteredTags);
                    filterTagsDirty = false;
                }
            }
            else if (allowedFilteredTags.Count > 0)
            {
                allowedFilteredTags.Clear();
                filterTagsDirty = true;
                filterSignature = null;
            }

            sorted.Clear();
            foreach (var line in lines.Values)
                if (line.mass > 0f || line.amount > 0f || allowedFilteredTags.Contains(line.tag)) sorted.Add(line);
            sorted.Sort((a, b) =>
            {
                int c = b.mass.CompareTo(a.mass);
                return c != 0 ? c : string.CompareOrdinal(a.name, b.name);
            });
        }

        /// <summary>Update the status items to match <see cref="sorted"/>.</summary>
        private void Show()
        {
            var opts = StoringWhatOptions.Current;
            int max = Mathf.Clamp(opts.MaxLines, 1, 30);
            int count = Mathf.Min(sorted.Count, max);
            string color = CurrentColor(opts.ItemTextColor);

            for (int i = 0; i < count; i++)
            {
                var line = sorted[i];
                if (line.text != null && line.textAmount == line.amount && ReferenceEquals(line.textColor, color))
                    continue;
                line.text = FormatLine(line.name, line.kind, line.amount, color);
                line.textAmount = line.amount;
                line.textColor = color;
            }

            // Same item types in the same order: the text is read live, nothing to re-add.
            bool same = count == shown.Count;
            for (int i = 0; same && i < count; i++)
                same = shown[i] == sorted[i];

            StatusItem wantExtra = null;
            if (sorted.Count > count)
            {
                wantExtra = MoreStatus;
                int rest = sorted.Count - count;
                if (extra.text == null || extra.textAmount != rest || !ReferenceEquals(extra.textColor, color))
                {
                    extra.text = "<color=#" + color + ">+" + rest + " more item type" + (rest == 1 ? "" : "s") + "</color>";
                    extra.textAmount = rest;
                    extra.textColor = color;
                }
            }

            if (same && wantExtra == extraStatus) return;

            // Re-add everything so the lines keep their order on the card.
            foreach (var line in shown)
                if (line.handle != Guid.Empty) { selectable.RemoveStatusItem(line.handle); line.handle = Guid.Empty; }
            if (extra.handle != Guid.Empty) { selectable.RemoveStatusItem(extra.handle); extra.handle = Guid.Empty; }
            shown.Clear();

            for (int i = 0; i < count; i++)
            {
                var line = sorted[i];
                line.handle = selectable.AddStatusItem(StatusFor(line), line);
                shown.Add(line);
            }
            extraStatus = wantExtra;
            if (wantExtra != null)
                extra.handle = selectable.AddStatusItem(wantExtra, extra);
        }

        protected override void OnCleanUp()
        {
            if (selectable != null)
            {
                foreach (var line in shown)
                    if (line.handle != Guid.Empty) selectable.RemoveStatusItem(line.handle);
                if (extra.handle != Guid.Empty) selectable.RemoveStatusItem(extra.handle);
            }
            shown.Clear();
            allowedFilteredTags.Clear();
            filterComponents.Clear();
            itemComponentCache.Clear();
            base.OnCleanUp();
        }
    }
}

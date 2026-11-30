using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using SpaceCraft;
using UnityEngine;

namespace BaseStorageSearchPC
{
    [BepInPlugin("com.rjohn.planetcrafter.basestoragesearch", "Base Storage Search & Pull", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        public static bool IsWindowOpen { get; private set; }

        private ConfigEntry<KeyCode> _toggleKey;
        private ConfigEntry<float> _searchRadius;
        private ConfigEntry<string> _ignoreTag;
        private ConfigEntry<bool> _sortByCount;

        private string _searchQuery = "";
        private bool _focusSearchField;
        private Vector2 _listScroll;
        private Rect _windowRect = new Rect(180, 90, 680, 560);

        private class ItemEntry
        {
            public string GroupId;
            public string DisplayName;
            public int TotalCount;
            public List<(Inventory Inv, WorldObject Item)> Sources = new List<(Inventory, WorldObject)>();
        }

        private readonly List<ItemEntry> _items = new List<ItemEntry>();
        private string _statusMessage = "";
        private float _statusClearTime;
        private float _nextRefreshTime;

        private GUIStyle _windowStyle;
        private GUIStyle _boxStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _countLabelStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _textFieldStyle;
        private GUIStyle _statusStyle;

        private static bool IsRussian =>
            Application.systemLanguage == SystemLanguage.Russian ||
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase);

        private void Awake()
        {
            _toggleKey = Config.Bind("General", "ToggleWindowKey", KeyCode.F6, "Key to open/close Base Storage Search window.");
            _searchRadius = Config.Bind("Balance", "SearchRadius", 150f, "Max distance (in meters) to scan containers. Set 0 for unlimited range.");
            _ignoreTag = Config.Bind("Balance", "IgnoreContainerTag", "[NoPull]", "Containers with this tag in their custom name will be ignored.");
            _sortByCount = Config.Bind("General", "SortByCount", true, "Sort items by quantity descending (false = alphabetical).");

            var harmony = new Harmony("com.rjohn.planetcrafter.basestoragesearch");
            harmony.PatchAll(typeof(UiFreezePatch));

            Logger.LogInfo($"Base Storage Search & Pull v1.0.0 loaded! Press {_toggleKey.Value} in-game.");
        }

        private void SetWindowState(bool open)
        {
            IsWindowOpen = open;
            if (IsWindowOpen)
            {
                _searchQuery = "";
                _focusSearchField = true;
                RefreshStorageItems();
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
            else
            {
                Cursor.visible = false;
                Cursor.lockState = CursorLockMode.Locked;
            }
        }

        private void Update()
        {
            if (Input.GetKeyDown(_toggleKey.Value))
            {
                SetWindowState(!IsWindowOpen);
            }
            else if (IsWindowOpen && Input.GetKeyDown(KeyCode.Escape))
            {
                SetWindowState(false);
            }

            if (IsWindowOpen)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;

                if (Time.unscaledTime >= _nextRefreshTime)
                {
                    _nextRefreshTime = Time.unscaledTime + 1.5f;
                    RefreshStorageItems();
                }
            if (GUILayout.Button("X", _buttonStyle, GUILayout.Width(34), GUILayout.Height(30))) { SetWindowState(false); }
            }
        }

        private static PlayerMainController GetLocalPlayer()
        {
            try
            {
                return Managers.GetManager<PlayersManager>()?.GetActivePlayerController();
            }
            catch
            {
                return FindObjectOfType<PlayerMainController>();
            }
        }

        private static Inventory GetPlayerInventory(PlayerMainController player)
        {
            return player?.GetPlayerBackpack()?.GetInventory();
        }

        private static string GetDisplayName(Group group)
        {
            if (group == null) return string.Empty;
            string name = Readable.GetGroupName(group);
            return string.IsNullOrWhiteSpace(name) ? group.GetId() : name;
        }

        private void RefreshStorageItems()
        {
            _items.Clear();
            try
            {
                var inventories = InventoriesHandler.Instance?.GetAllInventories();
                if (inventories == null) return;

                var player = GetLocalPlayer();
                var playerInv = GetPlayerInventory(player);
                Vector3 playerPos = player != null ? player.transform.position : Vector3.zero;
                float maxDistSqr = _searchRadius.Value > 0f ? _searchRadius.Value * _searchRadius.Value : -1f;
                string ignoreTag = _ignoreTag.Value?.Trim() ?? "";

                var invWorldObjects = new Dictionary<int, WorldObject>();
                var allWorldObjects = WorldObjectsHandler.Instance?.GetAllWorldObjects();
                if (allWorldObjects != null)
                {
                    foreach (var wo in allWorldObjects.Values)
                    {
                        if (wo == null) continue;
                        int linkedInvId = wo.GetLinkedInventoryId();
                        if (linkedInvId > 0)
                        {
                            invWorldObjects[linkedInvId] = wo;
                        }
                    }
                }

                var grouped = new Dictionary<string, ItemEntry>();

                foreach (var kv in inventories)
                {
                    var inv = kv.Value;
                    if (inv == null || inv == playerInv) continue;

                    if (invWorldObjects.TryGetValue(kv.Key, out var containerWo))
                    {
                        if (!string.IsNullOrEmpty(ignoreTag))
                        {
                            string customText = containerWo.GetText();
                            if (!string.IsNullOrEmpty(customText) &&
                                customText.IndexOf(ignoreTag, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                continue;
                            }
                        }

                        if (maxDistSqr > 0f && player != null)
                        {
                            Vector3 pos = containerWo.GetPosition();
                            if (pos != Vector3.zero && (pos - playerPos).sqrMagnitude > maxDistSqr)
                            {
                                continue;
                            }
                        }
                    }

                    var inside = inv.GetInsideWorldObjects();
                    if (inside == null || inside.Count == 0) continue;

                    foreach (var wo in inside)
                    {
                        var grp = wo?.GetGroup();
                        if (grp == null) continue;
                        string id = grp.GetId();
                        if (string.IsNullOrEmpty(id)) continue;

                        if (!grouped.TryGetValue(id, out var entry))
                        {
                            entry = new ItemEntry
                            {
                                GroupId = id,
                                DisplayName = GetDisplayName(grp)
                            };
                            grouped[id] = entry;
                        }

                        entry.TotalCount++;
                        entry.Sources.Add((inv, wo));
                    }
                }

                _items.AddRange(grouped.Values);
                SortItems();
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Storage scan warning: {ex.Message}");
            }
        }

        private void SortItems()
        {
            if (_sortByCount.Value)
            {
                _items.Sort((a, b) =>
                {
                    int cmp = b.TotalCount.CompareTo(a.TotalCount);
                    return cmp != 0 ? cmp : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                });
            }
            else
            {
                _items.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            }
        }

        private void PullItems(ItemEntry entry, int maxCount)
        {
            var player = GetLocalPlayer();
            var playerInv = GetPlayerInventory(player);
            if (playerInv == null)
            {
                SetStatus(IsRussian ? "Ошибка: инвентарь игрока не найден." : "Error: Player inventory not found.");
                return;
            }

            int pulled = 0;
            for (int i = entry.Sources.Count - 1; i >= 0 && pulled < maxCount; i--)
            {
                if (playerInv.IsFull())
                {
                    break;
                }

                var (sourceInv, wo) = entry.Sources[i];
                if (sourceInv == null || wo == null) continue;

                var inside = sourceInv.GetInsideWorldObjects();
                if (inside == null || !inside.Contains(wo)) continue;

                if (playerInv.AddItem(wo))
                {
                    sourceInv.RemoveItem(wo);
                    pulled++;
                }
                else
                {
                    break;
                }
            }

            if (pulled > 0)
            {
                SetStatus(IsRussian
                    ? $"Взято: {entry.DisplayName} x{pulled}"
                    : $"Pulled: {entry.DisplayName} x{pulled}");
                RefreshStorageItems();
            }
            if (GUILayout.Button("X", _buttonStyle, GUILayout.Width(34), GUILayout.Height(30))) { SetWindowState(false); }
            else if (playerInv.IsFull())
            {
                SetStatus(IsRussian ? "Рюкзак заполнен!" : "Backpack is full!");
            }
        }

        private void SetStatus(string msg)
        {
            _statusMessage = msg;
            _statusClearTime = Time.unscaledTime + 3.0f;
        }

        private void InitStyles()
        {
            if (_windowStyle != null) return;

            var bgTex = MakeTex(2, 2, new Color(0.06f, 0.08f, 0.12f, 1.0f));
            var boxTex = MakeTex(2, 2, new Color(0.09f, 0.12f, 0.18f, 1.0f));

            _windowStyle = new GUIStyle(GUI.skin.window)
            {
                normal = { background = bgTex, textColor = Color.white },
                onNormal = { background = bgTex, textColor = Color.white },
                fontSize = 16,
                fontStyle = FontStyle.Bold,
                padding = new RectOffset(14, 14, 28, 14)
            };

            _boxStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = boxTex, textColor = Color.white },
                padding = new RectOffset(10, 10, 8, 8)
            };

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.55f, 0.85f, 1.0f) }
            };

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                normal = { textColor = Color.white }
            };

            _countLabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                normal = { textColor = new Color(0.45f, 0.95f, 0.55f) }
            };

            _buttonStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold
            };

            _textFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 15
            };

            _statusStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(1.0f, 0.85f, 0.4f) }
            };
        }

        private static Texture2D MakeTex(int w, int h, Color col)
        {
            var pix = new Color[w * h];
            for (int i = 0; i < pix.Length; i++) pix[i] = col;
            var tex = new Texture2D(w, h);
            tex.SetPixels(pix);
            tex.Apply();
            return tex;
        }

        private void OnGUI()
        {
            if (Event.current != null && Event.current.type == EventType.KeyDown)
            {
                if (Event.current.keyCode == _toggleKey.Value)
                {
                    Event.current.Use();
                    SetWindowState(!IsWindowOpen);
                }
                else if (IsWindowOpen && Event.current.keyCode == KeyCode.Escape)
                {
                    Event.current.Use();
                    SetWindowState(false);
                }
            }

            if (!IsWindowOpen) return;

            InitStyles();

            string title = IsRussian
                ? $"Поиск и забор со склада [{_toggleKey.Value}]"
                : $"Base Storage Search & Pull [{_toggleKey.Value}]";

            GUI.backgroundColor = Color.white;
            GUI.Box(_windowRect, GUIContent.none, _windowStyle);
            _windowRect = GUI.Window(948272, _windowRect, DrawWindow, title, _windowStyle);
        }

        private void DrawWindow(int windowId)
        {
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("StorageSearchInput");
            _searchQuery = GUILayout.TextField(_searchQuery, _textFieldStyle, GUILayout.Height(30), GUILayout.ExpandWidth(true));

            if (!string.IsNullOrEmpty(_searchQuery) && GUILayout.Button("X", _buttonStyle, GUILayout.Width(32), GUILayout.Height(30)))
            {
                _searchQuery = "";
                _focusSearchField = true;
            }

            string sortLabel = _sortByCount.Value
                ? (IsRussian ? "Сорт: Кол-во" : "Sort: Count")
                : (IsRussian ? "Сорт: А-Я" : "Sort: A-Z");
            if (GUILayout.Button(sortLabel, _buttonStyle, GUILayout.Width(115), GUILayout.Height(30)))
            {
                _sortByCount.Value = !_sortByCount.Value;
                SortItems();
            }

            if (GUILayout.Button(IsRussian ? "Обновить" : "Refresh", _buttonStyle, GUILayout.Width(95), GUILayout.Height(30)))
            {
                RefreshStorageItems();
            }
            if (GUILayout.Button("X", _buttonStyle, GUILayout.Width(34), GUILayout.Height(30))) { SetWindowState(false); }
            GUILayout.EndHorizontal();

            if (_focusSearchField)
            {
                GUI.FocusControl("StorageSearchInput");
                _focusSearchField = false;
            }

            GUILayout.BeginHorizontal();
            string radiusInfo = _searchRadius.Value > 0f
                ? (IsRussian ? $"Радиус: {_searchRadius.Value:0} м" : $"Radius: {_searchRadius.Value:0}m")
                : (IsRussian ? "Радиус: Вся планета" : "Radius: Global");
            GUILayout.Label(radiusInfo, _headerStyle);

            if (!string.IsNullOrEmpty(_statusMessage) && Time.unscaledTime < _statusClearTime)
            {
                GUILayout.FlexibleSpace();
                GUILayout.Label(_statusMessage, _statusStyle);
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginVertical(_boxStyle, GUILayout.ExpandHeight(true));
            _listScroll = GUILayout.BeginScrollView(_listScroll);

            string q = _searchQuery?.Trim() ?? "";
            int shown = 0;

            foreach (var entry in _items)
            {
                if (!string.IsNullOrEmpty(q) &&
                    entry.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                    entry.GroupId.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                shown++;
                GUILayout.BeginHorizontal();
                GUILayout.Label(entry.DisplayName, _labelStyle, GUILayout.ExpandWidth(true));
                GUILayout.Label($"x{entry.TotalCount}", _countLabelStyle, GUILayout.Width(75));

                if (GUILayout.Button(IsRussian ? "+1" : "Take 1", _buttonStyle, GUILayout.Width(72), GUILayout.Height(25)))
                {
                    PullItems(entry, 1);
                }
                GUI.enabled = entry.TotalCount > 5;
                if (GUILayout.Button(IsRussian ? "+5" : "Take 5", _buttonStyle, GUILayout.Width(72), GUILayout.Height(25)))
                {
                    PullItems(entry, 5);
                }
                GUI.enabled = entry.TotalCount > 1;
                if (GUILayout.Button(IsRussian ? "Макс" : "Fill", _buttonStyle, GUILayout.Width(65), GUILayout.Height(25)))
                {
                    PullItems(entry, entry.TotalCount);
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
            }

            if (shown == 0)
            {
                GUILayout.Label(
                    IsRussian ? "Ничего не найдено в контейнерах поблизости." : "No matching items found in nearby storage.",
                    _labelStyle);
            }

            GUILayout.EndScrollView();
            GUILayout.EndVertical();

            GUI.DragWindow(new Rect(0, 0, 10000, 28));
        }
    }

    [HarmonyPatch(typeof(WindowsHandler), nameof(WindowsHandler.GetHasUiOpen))]
    public static class UiFreezePatch
    {
        static void Postfix(ref bool __result)
        {
            if (Plugin.IsWindowOpen)
            {
                __result = true;
            }
        }
    }
}





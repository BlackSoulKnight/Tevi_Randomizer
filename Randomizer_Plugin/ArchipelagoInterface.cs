using Archipelago.MultiClient.Net;
using Archipelago.MultiClient.Net.BounceFeatures.DeathLink;
using Archipelago.MultiClient.Net.Enums;
using Archipelago.MultiClient.Net.Helpers;
using Archipelago.MultiClient.Net.Models;
using Archipelago.MultiClient.Net.Packets;
using Map;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using TeviRandomizer.TeviRandomizerSettings;
using TMPro;
using UnityEngine;

/*
 * Things missing:
 * () Automatic reconnect after loosing connection
 * () Send all Locations once after a disconnect
 * () Disconnect from a server
 */

namespace TeviRandomizer
{


    public class ArchipelagoInterface : MonoBehaviour
    {
        [Flags] enum PopupChoice
        {
            None = 0,
            Progression = 1,
            Sigils = 2,
            All = 4,
        }
        public const ItemList.Type remoteItem = ItemList.Type.I10;
        public const ItemList.Type remoteItemProgressive = ItemList.Type.I11;
        public const string AP_WORLD_VERSION = "0.7.6";
        public const string ConnectionLost = "APLost";

        private class LocationData
        {
            public string item { get; set; }
            public long player { get; set; }
            public bool progressive { get; set; }
            public bool trap;
            public long id { get; set; }
        }

        public static ArchipelagoInterface Instance = null;
        public string connectVersion;
        private ArchipelagoSession session = null;
        private string uri, user, password;
        private int port;
        private long player;
        private LoginResult loginResult = null;
        public bool isConnected = false;
        public bool isSynced = false;
        private DeathLinkService deathLink = null;
        private bool deathLinkTriggered = false;
        private bool lostConnection = false;
        private int StartIDTeleporter = -1;
        private int EndIDTeleporter = -1;
        private int StartIDTrap = -1;
        private int EndIDTrap = -1;
        private Dictionary<string, LocationData> locations = new Dictionary<string, LocationData>();
        private Dictionary<int, int> transitionData = new Dictionary<int, int>();
        public int currentItemNR = 0;
        private Dictionary<long, string> PlayerNames = new Dictionary<long, string>();
        private PopupChoice ItemPopUpChoice = PopupChoice.None;
        public bool connectToRoom(string uri, int port, string user, string password = null)
        {
            if (session != null && session.Socket.Connected)
            {
                session.Socket.DisconnectAsync();
                isConnected = false;
            }

            PlayerHintQueue.Clear();
            PlayerHints.Clear();
            session = ArchipelagoSessionFactory.CreateSession(uri, port);
            try
            {
                loginResult = session.TryConnectAndLogin("Tevi", user, ItemsHandlingFlags.IncludeStartingInventory, password: password);
            }
            catch (Exception e)
            {
                loginResult = new LoginFailure(e.GetBaseException().Message);
            }

            if (!loginResult.Successful)
            {
                LoginFailure failure = (LoginFailure)loginResult;
                string errorMessage = $"Failed to Connect as {user}:";
                foreach (string error in failure.Errors)
                {
                    errorMessage += $"\n    {error}";
                }
                foreach (ConnectionRefusedError error in failure.ErrorCodes)
                {
                    errorMessage += $"\n    {error}";
                }
                Debug.LogError(errorMessage);
                UI.UI.finishedText.GetComponent<TextMeshProUGUI>().text = "Failed to connect to Server.";
                UI.UI.finishedText.SetActive(true);

                return false; // Did not connect, show the user the contents of `errorMessage`
            }

            LoginSuccessful success = (LoginSuccessful)loginResult;
            Debug.Log(success.SlotData);

            if (success.SlotData.ContainsKey("version"))
            {
                connectVersion = (string)success.SlotData["version"];
                if(connectVersion =="0.0.0" && success.SlotData.ContainsKey("backup_version"))
                    connectVersion = (string)success.SlotData["backup_version"];

                if (connectVersion != AP_WORLD_VERSION)
                    Debug.LogWarning($"AP World version: {connectVersion} does not match with Client \n Expected: {AP_WORLD_VERSION}");
            }
            else
            {
                Debug.LogWarning($"AP World version: not existence");
            }
            this.uri = uri;
            this.port = port;
            this.user = user;
            this.password = password;
            this.player = session.ConnectionInfo.Slot;
            this.isConnected = true;
            this.isSynced = false;
            this.currentItemNR = 0;
            if ((bool)Randomizer.settings["DeathLink"].Value)
                enableDeathLink();
            lostConnection = false;
            PlayerNames.Clear();
            foreach(var info in session.Players.AllPlayers)
            {
                PlayerNames.Add(info.Slot, info.Alias);
            }

            if (success.SlotData.ContainsKey("options"))
                setCustomFlags((JObject)success.SlotData["options"]);

            if (success.SlotData.ContainsKey("StartIDTeleporter"))
            {
                StartIDTeleporter = (int)(long)success.SlotData["StartIDTeleporter"];
                EndIDTeleporter = StartIDTeleporter + Enum.GetValues(typeof(TeleporterRando.TeleporterLoc)).Length;
            }
            if (success.SlotData.ContainsKey("StartIDTrap"))
            {
                StartIDTrap = (int)(long)success.SlotData["StartIDTrap"];
                EndIDTrap = StartIDTrap + Enum.GetValues(typeof(TeviTraps.Traps)).Length;

            }

            getOwnLocationData().Wait();
            getOwnTransitionData(success.SlotData["transitionData"]);
            UI.UI.checkApWorldLocationCheck = true;
            session.Hints.TrackHints(HintPackage);
            return true;
        }


        private void setCustomFlags(JObject optionData)
        {
            Debug.Log(optionData);
            LocationData locationData = new LocationData();
            ItemPopUpChoice = PopupChoice.None;

            if (optionData.ContainsKey("popupAll") && (bool)optionData.GetValue("popupAll"))
                ItemPopUpChoice |= PopupChoice.All;

            if (optionData.ContainsKey("popupProgression") && (bool)optionData.GetValue("popupProgression"))
                ItemPopUpChoice |= PopupChoice.Progression;

            if (optionData.ContainsKey("popupBadge") && (bool)optionData.GetValue("popupBadge"))
                ItemPopUpChoice |= PopupChoice.Sigils;

            TeviSettings.customFlags[CustomFlags.CebleStart] = (bool)optionData.GetValue("celia_sable");
            TeviSettings.customFlags[CustomFlags.SuperBosses] = (bool)optionData.GetValue("superBosses");
            TeviSettings.GoMode = (int)(long)optionData.GetValue("goal_count");
            if (optionData.ContainsKey("traverse_mode"))
            {
                TeviSettings.customFlags[CustomFlags.TeleporterRando] = (int)optionData.GetValue("traverse_mode") == 2;

            }
            if (optionData.ContainsKey("goal_type"))
            {
                switch ((int)optionData.GetValue("goal_type"))
                {
                    case 1:
                        TeviSettings.goalType = GoalType.BossDefeat;
                        break;
                    case 0:
                    default:
                        TeviSettings.goalType = GoalType.AstralGear;
                        break;
                }
            }
            else
                TeviSettings.goalType = GoalType.AstralGear;

            //depcriated
            if (optionData.ContainsKey("free_attack_up"))
            {
                long extraPotions = (long)optionData.GetValue("free_attack_up");
                TeviSettings.extraPotions = [(int)extraPotions, (int)extraPotions];
            }
            if (optionData.ContainsKey("teleporter_mode"))
                TeviSettings.customFlags[CustomFlags.TeleporterRando] = (bool)optionData.GetValue("teleporter_mode");

        }

        private void toggleDeathLink()
        {
            if (deathLink == null)
            {
                deathLink = session.CreateDeathLinkService();
                deathLink.EnableDeathLink();
                deathLink.OnDeathLinkReceived += (deathLinkObject) =>
                {
                    deathLinkTriggered = true;
                };
            }
            else
            {
                deathLink.DisableDeathLink();
                deathLink = null;
            }
        }
        private void enableDeathLink()
        {
            deathLink = session.CreateDeathLinkService();
            deathLink.EnableDeathLink();
            deathLink.OnDeathLinkReceived += (deathLinkObject) =>
            {
                deathLinkTriggered = true;
            };            
        }
        private void disableDeathLink()
        {
            if (deathLink != null)
            {
                deathLink.DisableDeathLink();
                deathLink = null;
            }
        }

        public void disconnect()
        {
            if (session?.Socket?.DisconnectAsync() != null)
            {
                this.isConnected = false;
            }

        }

        public string causeOfDeath = "Rabbit Sleepy";
        public void triggerDeathLink()
        {
            if (deathLink == null) return;
            if (!deathLinkTriggered)
            {
                deathLink.SendDeathLink(new DeathLink(user, causeOfDeath));
                causeOfDeath = "Rabbit Sleepy";
            }
            deathLinkTriggered = false;
        }
        public bool isDeathLinkTriggered()
        {
            return deathLinkTriggered;
        }

        public void updateTransitionVisited(int[] transitionList)
        {
            if (isConnected)
            {
                session.DataStorage[Scope.Slot, "transitionVisited"] = transitionList;
            }
        }
        public void updateCurretMap(int map)
        {
            if (isConnected)
            {
                session.DataStorage[Scope.Slot, "currentMap"] = map;
            }
        }
        public async Task getOwnLocationData() {
            locations.Clear();
            long[] locs = session.Locations.AllLocations.ToArray();
            var a = session.Locations.ScoutLocationsAsync(locs).Result;
            foreach (long loc in locs)
            {
                if (!a.ContainsKey(loc))
                {
                    Debug.Log("==SAD==");
                    continue;
                }
                LocationData locationData = new LocationData();
                if (a[loc] == null || String.IsNullOrEmpty(a[loc].ItemName))
                {
                    locationData.player = 0;
                    locationData.progressive = false;
                    if (String.IsNullOrEmpty(a[loc].ItemName))
                    {
                        Debug.LogError($"Player:{a[loc].Player.Name} Game:{a[loc].Player.Game}, ItemId:{a[loc].ItemId}");
                        locationData.player = a[loc].Player;
                        locationData.progressive = (a[loc].Flags & ItemFlags.Advancement) != 0;
                        locationData.trap = (a[loc].Flags & ItemFlags.Trap) != 0;
                    }
                    else
                        Debug.LogError($"There is no Data for this Location {loc}");
                    locationData.id = loc;
                    locationData.item = "No item name";
                }
                else
                {
                    if (TeviSettings.DisplayNameToItem.ContainsKey(a[loc].ItemName))
                    {
                        locationData.item = TeviSettings.DisplayNameToItem[a[loc].ItemName].Name;
                    }
                    else
                        locationData.item = a[loc].ItemName;
                    locationData.player = a[loc].Player;
                    locationData.progressive = (a[loc].Flags & ItemFlags.Advancement) != 0;
                    locationData.trap = (a[loc].Flags & ItemFlags.Trap) != 0;
                    locationData.id = loc;
                }
                locations.Add(session.Locations.GetLocationNameFromId(loc, "Tevi"), locationData);
            }
            storeData();
        }
        public void getOwnTransitionData(object slotData) {
            transitionData.Clear();
            foreach (JObject item in (JArray)slotData) {
                transitionData.Add((int)item.GetValue("from"), (int)item.GetValue("to"));
            }
        }
        public void sendMessage(string msg)
        {
            if (isConnected)
            {
                session.Say(msg);
            }
        }
        public string[] getApLocationNames()
        {
            return locations.Keys.ToArray();
        }
        public bool checkoutLocation(string location)
        {
            if (this.isConnected)
            {
                long id;
                if (locations.ContainsKey(location))
                {
                    id = locations[location].id;
                    session.Locations.CompleteLocationChecks(id);
                }
                else
                {
                    Debug.LogError("location not found in Location Dictionary");
                    return false;
                }
                return true;
            }
            return false;
        }

        public void sendGOAL()
        {
            if (this.isConnected)
            {
                var statusUpdatePacket = new StatusUpdatePacket();
                statusUpdatePacket.Status = ArchipelagoClientState.ClientGoal;
                session.Socket.SendPacket(statusUpdatePacket);
            }
        }

        public void storeData()
        {
            RandomizerPlugin.__itemData.Clear();
            foreach (var entry in locations)
            {
                string item = entry.Value.item;
                
                if (entry.Value.player != player)
                {
                    item = "Remote";
                }
                RandomizerPlugin.__itemData.Add(entry.Key,item);
            }
            TeviSettings.transitionData = transitionData;
        }


        public bool isItemNative(string Location)
        {
            if(locations.ContainsKey(Location))
                return locations[Location].player == this.player;
            Debug.LogWarning($"Location {Location} not found");
            return true;
        }
        public bool isItemNative(ItemList.Type item, byte slot)
        {
            string Location = $"{item} #{slot}";
            if (LocationTracker.APLocationName.ContainsKey(Location))
                return isItemNative(LocationTracker.APLocationName[Location]);
            Debug.LogWarning($"Location {Location} not found");
            return true;
        }

        public bool isItemProgessive(string Location)
        {
            if (locations.ContainsKey(Location))
                return locations[Location].progressive;
            Debug.LogWarning($"Location {Location} not found");
            return false;
        }
        public bool IsItemTrap(string Location) 
        {
            return locations.ContainsKey(Location) && locations[Location].trap;
        }
        public bool isItemProgessive(ItemList.Type item, byte slot)
        {
            string Location = $"{item} #{slot}";
            if (LocationTracker.APLocationName.ContainsKey(Location))
                return isItemProgessive(LocationTracker.APLocationName[Location]);
            Debug.LogWarning($"Location {Location} not found");
            return false;
        }
        public void announceScoutedLocation(ItemList.Type item, byte slot)
        {
            
            string location = LocationTracker.APLocationName[$"{item} #{slot}"];
            if (isItemNative(location) && !isItemProgessive(location)) return;
            long locationID = session.Locations.GetLocationIdFromName("Tevi", location);
            session.Locations.ScoutLocationsAsync(HintCreationPolicy.CreateAndAnnounceOnce, locationID);
        }

        public string getLocItemName(string Location) => locations.ContainsKey(Location) ? locations[Location].item : "LOCATION NOT FOUND";
        public string getLocItemName(ItemList.Type item,byte slot) => getLocItemName(LocationTracker.APLocationName[$"{item} #{slot}"]);

        public string getLocPlayerName(string Location) => locations.ContainsKey(Location) ? PlayerNames[locations[Location].player] : "Yourself";
        public string getLocPlayerName(ItemList.Type item, byte slot) => getLocPlayerName(LocationTracker.APLocationName[$"{item} #{slot}"]);

        public void ChangeRoom(int x,int y,int area)
        {
            if (!isConnected) return;
            session.DataStorage[Scope.Slot, "currentRoom"] = new List<int>() {x,y,area};
        }


        private static Dictionary<long,Hint> PlayerHints = new Dictionary<long,Hint>();
        private static Queue<Hint> PlayerHintQueue = new();
        private Action<Hint[]> HintPackage = (hints) =>
        {
            foreach (Hint hint in hints)
            {
                if (PlayerHints.ContainsKey(hint.LocationId))
                {
                    if (PlayerHints[hint.LocationId].Status == HintStatus.Priority && hint.Status != HintStatus.Priority)
                        PlayerHintQueue.Enqueue(PlayerHints[hint.LocationId]);
                    if (PlayerHints[hint.LocationId].Status != HintStatus.Priority && hint.Status == HintStatus.Priority)
                        PlayerHintQueue.Enqueue(PlayerHints[hint.LocationId]);
                    PlayerHints[hint.LocationId].Status = hint.Status;
                }
                else
                {
                    PlayerHints[hint.LocationId] = hint;
                    if (hint.Status == HintStatus.Priority)
                        PlayerHintQueue.Enqueue(hint);
                }
            }
        };

        void Awake()
        {
        }
        void Update()
        {
            if (WorldManager.Instance != null && !EventManager.Instance.IsChangingMap() && WorldManager.Instance.MapInited && GemaUIPauseMenu.Instance.GetAllowPause() && !GameSystem.Instance.isAnyPause() && (EventManager.Instance.getMode() == EventMode.Mode.OFF || EventManager.Instance.EventTime > 300f))

                if (lostConnection)
                {
                ChatSystemPatch.addNewChatLine("a", "Lost connection To the AP Server");
                ChatSystemPatch.startChat(ConnectionLost);
                lostConnection = false;
                }

            if (session?.Socket?.Connected != true)
            {
                if (isConnected)
                {
                    lostConnection = true;
                }
                isConnected = false;
                return;
            }

            if (WorldManager.Instance != null && !EventManager.Instance.IsChangingMap() && WorldManager.Instance.MapInited && GemaUIPauseMenu.Instance.GetAllowPause() && !GameSystem.Instance.isAnyPause() && (EventManager.Instance.getMode() == EventMode.Mode.OFF || EventManager.Instance.EventTime > 300f))
            {
                if (deathLinkTriggered)
                {
                    GameObject.FindGameObjectWithTag("MainCharacter")?.GetComponent<playerController>()?.ReduceHealth(int.MaxValue, true);
                }

                ItemList.Type teviItem;
                if(currentItemNR < session.Items.AllItemsReceived.Count)
                {
                    ItemInfo item = session.Items.AllItemsReceived[currentItemNR];
                    byte value = 1;
                    string name = "";
                    string desc = "";
                    bool skiphud = true;
                    int itemID = (int)item.ItemId;
                    if (StartIDTeleporter > 0 && itemID >= StartIDTeleporter && itemID <= EndIDTeleporter)
                    {
                        name = item.ItemName;
                        desc = $"{name} is now available.";
                        value = (byte)(itemID - StartIDTeleporter);
                        itemID = (byte)TeviSettings.PortalItem;
                        skiphud = !ItemPopUpChoice.HasFlag(PopupChoice.Progression);
                    }
                    if(StartIDTrap > 0 && itemID >= StartIDTrap && itemID < EndIDTrap)
                    {
                        name = item.ItemName;
                        value = (byte)(itemID - StartIDTrap);
                        itemID = (byte)RandomizerPlugin.Trap;
                    }
                    teviItem = (ItemList.Type)itemID;
                    var em = EventManager.Instance;

                    int flags = (int)ItemPopUpChoice;
                    if (ItemPopUpChoice.HasFlag(PopupChoice.Progression) && TeviSettings.ProgressionItems.Contains(teviItem.ToString()))
                        skiphud = false;
                    if (ItemPopUpChoice.HasFlag(PopupChoice.Sigils) && teviItem.ToString().Contains("BADGE"))
                        skiphud = false;
                    if (ItemPopUpChoice.HasFlag(PopupChoice.All))
                        skiphud = false;

                    if (teviItem == RandomizerPlugin.Trap)
                        skiphud = true;

                    ItemDistributionSystem.EnqueueItem(new(teviItem,value,true,name,desc,skipHUD:skiphud));
                    currentItemNR++;
                }

                while(PlayerHintQueue.Count > 0)
                {
                    Hint hint = PlayerHintQueue.Dequeue();
                    string loc = session.Locations.GetLocationNameFromId(hint.LocationId);
                    string itemName = getLocItemName(loc);
                    if(TeviSettings.NametoItem.ContainsKey(itemName))
                        itemName = TeviSettings.TeviToDisplayName(itemName);
                    if (hint.Status == HintStatus.Priority)
                        HintSystemPatch.CreateCustomTodo(loc, itemName);
                    else
                        HintSystemPatch.RemoveCustomTodo(loc);
                }
            }
        }
    }
    
}

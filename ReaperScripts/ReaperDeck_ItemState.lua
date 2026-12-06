-- ReaperDeck_ItemState.lua
--
-- Publishes settings of the selected items for the Macro Deck plugin "ReaperDeck"
-- (actions "Item ruler" and "Item"). Runs in the background (defer loop) until REAPER closes or the
-- script is stopped.
--
-- ExtState "ReaperControl" / "ItemRuler" (not persisted):
--   "1" .. "6"  all selected items use this mode (observed ITEMRULER values, not the menu order):
--               1 Item time, 2 Source time, 3 Item H:M:S:F, 4 Item beats,
--               5 Item beats minimal, 6 Source time H:M:S:F
--   "0"         no item selected, or the ruler is off
--   "mixed"     the selected items use different modes
--
-- ExtState "ReaperControl" / <key> for every entry of ITEM_PROPERTIES below:
--   "1" all selected items have it on, "0" off or nothing selected, "mixed" different values.
--
-- While the script is not running the values are empty and the buttons show "Unavailable".

local SECTION = "ReaperControl"
local CHECK_INTERVAL = 0.1 -- seconds

-- Item settings to publish: ExtState key = GetMediaItemInfo_Value parameter name, or a function
-- (item) -> true/false for anything that is not an item parameter.
-- To add one: one line here, plus one line in Actions/ItemAction.cs with State: SelectedItems("<key>").
local ITEM_PROPERTIES = {
  ItemMute = "B_MUTE",
  ItemLock = "C_LOCK",
  ItemLoop = "B_LOOPSRC",
  ItemPlayAllTakes = "B_ALLTAKESPLAY",
  -- FX chain window of the active take is open (TakeFX_GetChainVisible: -1 = hidden).
  ItemFXChain = function(item)
    local take = reaper.GetActiveTake(item)
    return take ~= nil and reaper.TakeFX_GetChainVisible(take) ~= -1
  end,
}

local FORCE_INTERVAL = 0.5 -- seconds: also re-read without project changes (e.g. FX window opened)

local lastCheck = 0
local lastForced = 0
local lastSignature = nil
local lastValues = {}

local function publish(key, value)
  if lastValues[key] ~= value then
    lastValues[key] = value
    reaper.SetExtState(SECTION, key, value, false)
  end
end

-- ITEMRULER <mode> 0 0 in the item's state chunk; missing when the item has no ruler.
local function ruler_mode(item)
  local ok, chunk = reaper.GetItemStateChunk(item, "", false)
  if not ok then return "0" end
  return chunk:match("\nITEMRULER%s+(%d+)") or "0"
end

-- One value for all selected items: the common value, "0" for no selection, "mixed" otherwise.
local function common(read)
  local count = reaper.CountSelectedMediaItems(0)
  if count == 0 then return "0" end

  local first = read(reaper.GetSelectedMediaItem(0, 0))
  for i = 1, count - 1 do
    if read(reaper.GetSelectedMediaItem(0, i)) ~= first then
      return "mixed"
    end
  end
  return first
end

-- Cheap check whether anything relevant may have changed: project tab, project edits
-- (item setting actions are undoable), and which items are selected.
local function signature()
  local parts = {
    tostring(reaper.EnumProjects(-1)),
    reaper.GetProjectStateChangeCount(0),
  }
  for i = 0, reaper.CountSelectedMediaItems(0) - 1 do
    parts[#parts + 1] = tostring(reaper.GetSelectedMediaItem(0, i))
  end
  return table.concat(parts, "|")
end

-- Volume in dB, for the volume fader below.
local VOL_MIN, VOL_MAX = -60, 12 -- dB; VOL_MIN and below = -inf

local function to_db(v)
  if v <= 0 then return VOL_MIN end
  return math.max(VOL_MIN, 20 * math.log(v, 10))
end

local function from_db(db)
  if db <= VOL_MIN then return 0 end
  return 10 ^ (math.min(db, VOL_MAX) / 20)
end

-- The loudest selected item (in dB, the object itself) and how many are selected.
local function loudest()
  local loudestDb, loudestObj
  local count = reaper.CountSelectedMediaItems(0)
  for i = 0, count - 1 do
    local obj = reaper.GetSelectedMediaItem(0, i)
    local db = to_db(reaper.GetMediaItemInfo_Value(obj, "D_VOL"))
    if not loudestDb or db > loudestDb then loudestDb, loudestObj = db, obj end
  end
  return loudestDb, loudestObj, count
end

-- Name for the fader label (Macro Deck variable reaper_item_name): the active take of the loudest
-- selected item, i.e. the one whose volume the fader shows, plus "(+n)" for the other selected ones.
-- Empty when nothing is selected.
local function publish_names()
  local _, item, count = loudest()
  if not item then
    publish("ItemName", "")
    return
  end
  local take = reaper.GetActiveTake(item)
  local name = take and reaper.GetTakeName(take) or ""
  publish("ItemName", count > 1 and string.format("%s (+%d)", name, count - 1) or name)
end

-- Faders (Macro Deck variables "REAPER: Item volume / pan"): "Item<Name>" is the value of the
-- reference item - the loudest selected one, whose name the label variables show ("-" when nothing is
-- selected). The plugin sends "Item<Name>Set" = "<seq>|<value>": the reference item is set to that
-- value and all other selected items move by the same amount (spacing kept, each held in the range).
-- "Item<Name>Commit" = "<seq>" after the fader was let go makes the whole movement one undo step.
-- To add one: an entry here, plus one in Reaper/VolumeVariables.cs.
local FADERS = {
  Volume = { min = VOL_MIN, max = VOL_MAX, fmt = "%.2f", undo = "Item volume", -- dB
    read = function(i) return to_db(reaper.GetMediaItemInfo_Value(i, "D_VOL")) end,
    write = function(i, v) reaper.SetMediaItemInfo_Value(i, "D_VOL", from_db(v)) end },
  -- Pan of the active take, -100 (left) ... +100 (right) %. Items have no pan of their own; empty
  -- items (no take) are skipped.
  Pan = { min = -100, max = 100, fmt = "%.1f", undo = "Take pan",
    read = function(i)
      local take = reaper.GetActiveTake(i)
      return take and reaper.GetMediaItemTakeInfo_Value(take, "D_PAN") * 100
    end,
    write = function(i, v)
      local take = reaper.GetActiveTake(i)
      if take then reaper.SetMediaItemTakeInfo_Value(take, "D_PAN", v / 100) end
    end },
}

local function fader_text(f)
  local _, ref = loudest()
  local value = ref and f.read(ref)
  return value and string.format(f.fmt, value) or "-"
end

local function apply_fader(f, target)
  local _, ref = loudest()
  local current = ref and f.read(ref)
  if not current then return end
  local delta = target - current
  for i = 0, reaper.CountSelectedMediaItems(0) - 1 do
    local obj = reaper.GetSelectedMediaItem(0, i)
    local value = f.read(obj)
    if value then f.write(obj, math.max(f.min, math.min(f.max, value + delta))) end
  end
  reaper.UpdateArrange()
end

for name, f in pairs(FADERS) do
  f.lastSet = reaper.GetExtState(SECTION, "Item" .. name .. "Set")
  f.lastCommit = reaper.GetExtState(SECTION, "Item" .. name .. "Commit")
  f.undoPending = false
end

-- Called on every defer cycle: fader moves must not wait for CHECK_INTERVAL.
local function handle_faders()
  for name, f in pairs(FADERS) do
    local key = "Item" .. name
    local set = reaper.GetExtState(SECTION, key .. "Set")
    if set ~= f.lastSet then
      f.lastSet = set
      local value = tonumber(set:match("|(.+)$") or "")
      if value then
        apply_fader(f, value)
        f.undoPending = true
        publish(key, fader_text(f))
      end
    end
    local commit = reaper.GetExtState(SECTION, key .. "Commit")
    if commit ~= f.lastCommit then
      f.lastCommit = commit
      if f.undoPending then
        f.undoPending = false
        reaper.Undo_OnStateChange2(0, f.undo .. " (Macro Deck)")
      end
    end
  end
end

local function publish_faders()
  for name, f in pairs(FADERS) do
    publish("Item" .. name, fader_text(f))
  end
end

local function update()
  publish_faders()
  publish_names()
  publish("ItemRuler", common(ruler_mode))
  for key, prop in pairs(ITEM_PROPERTIES) do
    publish(key, common(function(item)
      local on
      if type(prop) == "function" then
        on = prop(item)
      else
        on = reaper.GetMediaItemInfo_Value(item, prop) ~= 0
      end
      return on and "1" or "0"
    end))
  end
end

-- Started and stopped by the plugin (ScriptKeeper): "ItemStateRunning" tells it the script runs; the
-- plugin writes a changing "ItemStateHeartbeat" while it needs the values. Without a new heartbeat for
-- HEARTBEAT_TIMEOUT seconds (Macro Deck closed, no button needs it) the script ends itself.
local SCRIPT_NAME = "ItemState"
local HEARTBEAT_TIMEOUT = 10 -- seconds
reaper.SetExtState("ReaperControl", SCRIPT_NAME .. "Running", "1", false)
local lastBeat = reaper.GetExtState("ReaperControl", SCRIPT_NAME .. "Heartbeat")
local lastBeatTime, lastBeatCheck = reaper.time_precise(), 0

local function plugin_alive(now)
  if now - lastBeatCheck < 1 then return true end
  lastBeatCheck = now
  local beat = reaper.GetExtState("ReaperControl", SCRIPT_NAME .. "Heartbeat")
  if beat ~= lastBeat then
    lastBeat, lastBeatTime = beat, now
  end
  return now - lastBeatTime < HEARTBEAT_TIMEOUT
end

local function loop()
  local now = reaper.time_precise()
  if not plugin_alive(now) then return end -- no defer: the script ends, atexit cleans up
  handle_faders()
  if now - lastCheck >= CHECK_INTERVAL then
    lastCheck = now
    local sig = signature()
    if sig ~= lastSignature or now - lastForced >= FORCE_INTERVAL then
      lastSignature = sig
      lastForced = now
      update()
    end
  end
  reaper.defer(loop)
end

reaper.atexit(function()
  reaper.DeleteExtState(SECTION, "ItemName", false)
  for name in pairs(FADERS) do
    reaper.DeleteExtState(SECTION, "Item" .. name, false)
  end
  reaper.DeleteExtState("ReaperControl", SCRIPT_NAME .. "Running", false)
  reaper.DeleteExtState(SECTION, "ItemRuler", false)
  for key in pairs(ITEM_PROPERTIES) do
    reaper.DeleteExtState(SECTION, key, false)
  end
end)

loop()

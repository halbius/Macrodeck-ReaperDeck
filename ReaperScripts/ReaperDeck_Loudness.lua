-- ReaperDeck_Loudness.lua
--
-- Publishes the loudness of the master for the Macro Deck plugin "ReaperDeck" (widget "REAPER loudness",
-- variables reaper_lufs_*). Runs in the background (defer loop).
--
-- Source: REAPER's own "JS: Loudness Meter Peak/RMS/LUFS (Cockos)" in the master FX chain, or else in
-- the monitoring FX chain. No own measuring JSFX: the meter exposes its readings as output parameters.
-- Its option "Output loudness values as automation" does not need to be on.
--
-- Parameters are looked up by name, never by index: the indexes moved between REAPER versions
-- (7.82 added "Reset").
--
-- ExtState "ReaperControl" / "Loudness" (not persisted), about 10 times per second:
--   "<seq>|<status>|<lufs-m>|<lufs-s>|<lufs-i>|<lra>"
--   seq     counter, rises with every update (the plugin detects stale values by it)
--   status  ok | no_meter | no_params
--   values  one decimal; LUFS values below -100 (silence, e.g. -217.3) are clamped to -100;
--           LRA unchanged; empty when the meter has no such parameter or status is not ok.
-- Keep the format in sync with Reaper/LoudnessMonitor.cs.
--
-- Reset ("Reset now" in the meter): the plugin writes ExtState "ReaperControl" / "LoudnessReset" =
-- <unix time in seconds>. The script sets the meter's "Reset" parameter (REAPER 7.82 and later) and
-- deletes the key. Requests older than RESET_MAX_AGE seconds are dropped, so a leftover never resets
-- the meter at a later start.

local SECTION, KEY = "ReaperControl", "Loudness"
local INTERVAL = 0.1        -- seconds between updates (~10 Hz)
local RESCAN_INTERVAL = 2.0 -- seconds: check the FX chain again (meter moved, removed, added)
local FX_MATCH = "loudness meter" -- part of the FX name, lowercase
local RESET_KEY = "LoudnessReset"
local RESET_MAX_AGE = 30    -- seconds

-- Order of the values in the published string.
local OUTPUTS = {
  { key = "m",   param = "LUFS-M (output)", lufs = true },
  { key = "s",   param = "LUFS-S (output)", lufs = true },
  { key = "i",   param = "LUFS-I (output)", lufs = true },
  { key = "lra", param = "LRA (output)",    lufs = false },
}

-- Started and stopped by the plugin (ScriptKeeper): "LoudnessRunning" tells it the script runs; the
-- plugin writes a changing "LoudnessHeartbeat" (every 2 s) only while a loudness widget is open. Without
-- a new heartbeat for HEARTBEAT_TIMEOUT seconds (widget closed, Macro Deck or the plugin ended) the
-- script ends itself.
local SCRIPT_NAME = "Loudness"
local HEARTBEAT_TIMEOUT = 6 -- seconds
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

-- "  LUFS-M (output) " / "-LUFS-M (output)" -> "lufs-m (output)"
local function norm(s)
  s = (s or ""):gsub("^%s*%-?", ""):gsub("%s+$", "")
  return s:lower()
end

local state = { fx = nil, guid = nil, idx = {}, status = "no_meter" }

local function find_meter(master)
  for i = 0, reaper.TrackFX_GetCount(master) - 1 do
    local _, name = reaper.TrackFX_GetFXName(master, i)
    if name:lower():find(FX_MATCH, 1, true) then return i end
  end
  -- Monitoring FX: index offset 0x1000000.
  for i = 0, reaper.TrackFX_GetRecCount(master) - 1 do
    local fx = 0x1000000 + i
    local _, name = reaper.TrackFX_GetFXName(master, fx)
    if name:lower():find(FX_MATCH, 1, true) then return fx end
  end
  return nil
end

local function map_params(master, fx)
  local wanted = {}
  for _, out in ipairs(OUTPUTS) do wanted[norm(out.param)] = out.key end
  local idx, found = {}, 0
  for p = 0, reaper.TrackFX_GetNumParams(master, fx) - 1 do
    local _, pname = reaper.TrackFX_GetParamName(master, fx, p)
    local n = norm(pname)
    local key = wanted[n]
    if key and idx[key] == nil then
      idx[key] = p
      found = found + 1
    elseif n == "reset" and idx.reset == nil then
      idx.reset = p -- not counted: older meters have no reset parameter
    end
  end
  return idx, found
end

local function rescan(master)
  -- Same meter still at the same place: keep the mapping.
  if state.fx then
    local guid = reaper.TrackFX_GetFXGUID(master, state.fx)
    if guid and guid == state.guid then return end
  end

  state.fx, state.guid, state.idx = nil, nil, {}
  local fx = find_meter(master)
  if not fx then
    state.status = "no_meter"
    return
  end

  local idx, found = map_params(master, fx)
  if found == 0 then
    state.status = "no_params"
    return
  end

  state.fx, state.guid, state.idx = fx, reaper.TrackFX_GetFXGUID(master, fx), idx
  state.status = "ok"
end

local lastUpdate, lastScan, seq = 0, -1e9, 0

-- A reset request from the plugin: press the meter's "Reset now" (it sets the parameter back to 0).
local function handle_reset(master)
  local req = reaper.GetExtState(SECTION, RESET_KEY)
  if req == "" then return end
  reaper.DeleteExtState(SECTION, RESET_KEY, false)
  local at = tonumber(req)
  if not at or math.abs(os.time() - at) > RESET_MAX_AGE then return end
  local p = state.fx and state.idx.reset
  if p then reaper.TrackFX_SetParam(master, state.fx, p, 1) end
end

local function loop()
  local now = reaper.time_precise()
  if not plugin_alive(now) then return end -- no defer: the script ends, atexit cleans up

  if now - lastUpdate >= INTERVAL then
    lastUpdate = now
    local master = reaper.GetMasterTrack(0)

    if not state.fx or now - lastScan >= RESCAN_INTERVAL then
      lastScan = now
      rescan(master)
    end
    handle_reset(master)

    local parts = {}
    for n, out in ipairs(OUTPUTS) do
      local p = state.fx and state.idx[out.key]
      if p then
        local v = reaper.TrackFX_GetParam(master, state.fx, p)
        -- The meter reports values far below -100 in silence (e.g. -217.3).
        if out.lufs and v < -100 then v = -100 end
        parts[n] = string.format("%.1f", v)
      else
        parts[n] = ""
      end
    end

    seq = seq + 1
    reaper.SetExtState(SECTION, KEY,
      tostring(seq) .. "|" .. state.status .. "|" .. table.concat(parts, "|"), false)
  end
  reaper.defer(loop)
end

reaper.atexit(function()
  reaper.DeleteExtState("ReaperControl", SCRIPT_NAME .. "Running", false)
  reaper.DeleteExtState(SECTION, KEY, false)
end)

loop()

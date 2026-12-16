# Lautheitsanzeige in ReaperDeck (Stand 12.12.2026)

Ziel: Lautheit des Reaper-Masters (LUFS-M, LUFS-S, optional LUFS-I/LRA) in Macro Deck 3 als fortlaufenden Graphen anzeigen (später evtl. auch als Ringanzeige).

## Ergebnisse

- **Kein eigenes Mess-JSFX nötig.** Der mitgelieferte `JS: Loudness Meter Peak/RMS/LUFS (Cockos)` stellt die Werte als Ausgabe-Parameter bereit.
- **Die Option „Output loudness values as automation“ ist NICHT nötig.** Mit ausgeschalteter Option kamen beim Test während der Wiedergabe plausible Werte.
- **Parameter immer über den Namen suchen, nicht über den Index.** Die Indizes haben sich zwischen Reaper-Versionen verschoben (in 7.82 kam der Parameter „Reset“ dazu). Gemessen auf Christians System (Meter im Master-FX, Index 0, 26 Parameter):
  - 16: Peak/True peak dB (output)
  - 17: RMS-M (output)
  - 18: RMS-I (output)
  - 19: LUFS-M (output)
  - 20: LUFS-S (output)
  - 21: LUFS-I (output)
  - 22: LRA (output)
  - 14: Output loudness values as automation (off)
- **Bei Stille liefert der Meter Werte unter −100** (z. B. −217.3), also außerhalb des Slider-Bereichs −100…0. Das Script begrenzt alle LUFS-Werte auf −100 (LRA bleibt unverändert).
- Das Reaper-Web-Interface liefert keine FX-Parameter. Deshalb braucht es eine Lua-Brücke: `TrackFX_GetParam` → `SetExtState`.
- **EA Analyser** (Ko-fi, Ebin Augustin) kommt nicht als Basis in Frage: Er läuft nur unter Windows, ist Closed Source und hat keine dokumentierte Schnittstelle. Allenfalls als Vorbild für die Darstellung (Zielwert-Linien, Compliance-Anzeige).

## Lua-Brücke: ReaperDeck_LoudnessBridge.lua

- Sucht den Meter in den Master-FX, danach in den Monitoring-FX (Offset 0x1000000).
- Prüft die FX-Kette alle 2 s (per GUID) neu, damit ein verschobenes oder entferntes Meter erkannt wird.
- Schreibt ca. 10× pro Sekunde in die ExtState-Sektion `ReaperDeck` (nicht persistent):
  - `lufs_m`, `lufs_s`, `lufs_i`, `lra`: Werte mit einer Nachkommastelle
  - `lufs_status`: `ok` | `no_meter` | `no_params` | `stopped`
  - `lufs_seq`: Zähler, steigt bei jedem Update. Daran erkennt das Plugin veraltete Werte.
- Ist ein Toggle (erneut starten = beenden) und setzt beim Beenden `lufs_status=stopped`.
- Abfrage über das Web-Interface: `GET/EXTSTATE/ReaperDeck/lufs_m` → `EXTSTATE\tReaperDeck\tlufs_m\t-17.4`
- Getestet: funktioniert. Die Syntax wurde geprüft. Der Test in Reaper lief erfolgreich bis ins Web-Interface.
- Bei der Integration wie die anderen Scripts als eingebettete Ressource ausliefern (der Store lehnt .lua-Dateien ab), vgl. ScriptKeeper/ReaperScriptFiles.

## Geplanter Weg im Plugin (noch offen)

1. ReaperDeck fragt `lufs_m`/`lufs_s`/`lufs_status`/`lufs_seq` über das Web-Interface ab (5–10 Hz) und gibt sie als Variablen aus.
2. Ein Ringpuffer hält ca. 30–60 s Verlauf.
3. Ein eigenes Widget zeichnet den Verlauf mit der Macro-Deck-UI-Komponente `ui.chart` (`UiChart`, Punkte normalisiert auf 0..1, laut Docs dieselbe Komponente wie im eingebauten History-Graph-Widget). Mögliche Extras: Zielwert-Linie (z. B. −23 LUFS), Skala, Farben. Prüfen, ob das eingebaute History-Graph-Widget beliebige Variablen akzeptiert; dann reichen evtl. schon die Variablen.
4. Später möglich: dasselbe Widget mit Ringanzeige (`ui.gauge`).

Relevante Docs: https://docs.macro-deck.app/ui/components/chart/ · https://docs.macro-deck.app/ui/views/widget/ · https://docs.macro-deck.app/ui/components/

Die Umsetzung erfolgt in einer eigenen Claude-Code-Session auf Christians Rechner (lokaler Stand ist teils neuer als das GitHub-Repo).

## Idee: Loudness-Radar (Stand 13.12.2026)

Vorbild: RTW „Radar Display SW20005“ (Lizenz für TouchMonitor TM7/TM9). RTW beschreibt sie nur knapp als kreisförmige Lautheitsanzeige bzw. Verlaufsgraph für Momentary-Werte und deren Verlauf. Geplant ist das gängige Radar-Prinzip:

- Short-term-Verlauf radial aufgetragen, ein umlaufender Zeiger (z. B. 4 min pro Umlauf)
- außen ein Momentary-Ring
- in der Mitte der Integrated-Wert (LUFS-I)

### Umsetzung als eigenes Widget (nicht nur ein Ring-Widget)

Mehrere Macro-Deck-UI-Elemente werden mit `ui.layer` übereinandergelegt:

1. **Skala:** statische `ui.shape`-Pfade (Kreise, z. B. bei −23 LUFS als Zielwert-Ring).
2. **Verlauf:** `ui.shape` mit Pfad. Das Plugin rechnet den LUFS-S-Verlauf in Polarkoordinaten um und gibt ihn als Polygon aus. Die Pfad-Koordinaten liegen in einer Einheitsbox 0..1, erlaubt sind nur absolute Befehle (M, L, H, V, C, Q, A, Z). Eine Form hat nur eine Füllfarbe (`#rrggbb`, Verläufe sind nicht dokumentiert). Für die Farbzonen (unter Ziel, im Ziel, drüber) braucht es deshalb je einen eigenen Pfad, also z. B. drei Pfade.
3. **Momentary-Ring:** `ui.gauge` mit `StartAngle = 0` und `EndAngle = 360`, `Level` (0..1) über `UiValue.From(...)` gebunden. `LevelColor` ändert sich je nach Zone.
4. **Zeiger:** ein Linienpfad oder `ui.transform` (Drehung um einen Pivot).
5. **Mitte:** `ui.text` mit LUFS-I.

### Zuerst klären (Prototyp)

- **Pfad live aktualisieren:** Für `Color` sind Laufzeit-Updates dokumentiert (`set-properties`-Patch), für `Path` nicht. Ob sich `Path` an einen `UiValue` binden oder zur Laufzeit patchen lässt, ist die entscheidende Frage.
- **Last:** Grenzen für Leistung und Punktzahl sind nicht dokumentiert. Startwert: 1 Punkt pro Sekunde (240 Punkte bei 4 min pro Umlauf), den Pfad 2–4× pro Sekunde neu senden. Vor allem auf den Handy-Clients prüfen.
- **Seitenverhältnis:** Der Pfad dehnt sich mit der Box. Damit der Radar rund bleibt, das Widget quadratisch halten (z. B. 2×2).

Erster Schritt: ein quadratisches Test-Widget mit einem einzigen Pfad, den das Plugin laufend ändert. Läuft das flüssig, ist der Rest vor allem Fleißarbeit.

Docs: https://docs.macro-deck.app/ui/components/shape/ · https://docs.macro-deck.app/ui/components/gauge/ · https://docs.macro-deck.app/ui/components/transform/ · https://docs.macro-deck.app/ui/components/stack-and-layer/

## Script (aktuelle Fassung)

```lua
-- @description ReaperDeck: Loudness Bridge (Test)
-- @author Christian / ReaperDeck
-- @about
--   Liest die Lautheitswerte des Cockos "Loudness Meter Peak/RMS/LUFS"
--   vom Master (Master-FX oder Monitoring-FX) und legt sie im ExtState ab,
--   damit ReaperDeck sie ueber das Web-Interface abfragen kann:
--     GET/EXTSTATE/ReaperDeck/lufs_m
--     GET/EXTSTATE/ReaperDeck/lufs_s
--     GET/EXTSTATE/ReaperDeck/lufs_i
--     GET/EXTSTATE/ReaperDeck/lra
--     GET/EXTSTATE/ReaperDeck/lufs_status   (ok | no_meter | no_params | stopped)
--     GET/EXTSTATE/ReaperDeck/lufs_seq      (Zaehler, steigt bei jedem Update)
--   Beim Finden des Meters werden alle Parameter in die ReaScript-Konsole geschrieben.
--   Script erneut starten = beenden (Toggle).

local SECTION         = "ReaperDeck"
local INTERVAL        = 0.1   -- Sekunden zwischen Updates (~10 Hz)
local RESCAN_INTERVAL = 2.0   -- Sekunden: FX-Kette erneut pruefen
local FX_MATCH        = "loudness meter"  -- Teilstring im FX-Namen (lowercase)

local OUT_PARAMS = {
  lufs_m = "LUFS-M (output)",
  lufs_s = "LUFS-S (output)",
  lufs_i = "LUFS-I (output)",
  lra    = "LRA (output)",
}
local AUTO_PARAM = "Output loudness values as automation"

local function msg(s) reaper.ShowConsoleMsg(tostring(s) .. "\n") end

local function norm(s)
  s = (s or ""):gsub("^%s*%-?", ""):gsub("%s+$", "")
  return s:lower()
end

local function set(key, value)
  reaper.SetExtState(SECTION, key, value, false)
end

local status_now = nil
local function set_status(s)
  if s ~= status_now then
    status_now = s
    set("lufs_status", s)
  end
end

local state = { fx = nil, guid = nil, idx = {}, auto_idx = nil }

local function find_meter(master)
  local n = reaper.TrackFX_GetCount(master)
  for i = 0, n - 1 do
    local _, name = reaper.TrackFX_GetFXName(master, i)
    if name:lower():find(FX_MATCH, 1, true) then
      return i, name, "Master-FX"
    end
  end
  local m = reaper.TrackFX_GetRecCount(master)
  for i = 0, m - 1 do
    local fx = 0x1000000 + i
    local _, name = reaper.TrackFX_GetFXName(master, fx)
    if name:lower():find(FX_MATCH, 1, true) then
      return fx, name, "Monitoring-FX"
    end
  end
  return nil
end

local function map_params(master, fx)
  local idx, auto_idx = {}, nil
  local wanted = {}
  for key, pname in pairs(OUT_PARAMS) do wanted[norm(pname)] = key end

  local count = reaper.TrackFX_GetNumParams(master, fx)
  msg(string.format("Parameter (%d):", count))
  for p = 0, count - 1 do
    local _, pname = reaper.TrackFX_GetParamName(master, fx, p)
    local _, fval  = reaper.TrackFX_GetFormattedParamValue(master, fx, p)
    msg(string.format("  %2d: %-40s = %s", p, pname, fval))
    local key = wanted[norm(pname)]
    if key then idx[key] = p end
    if norm(pname) == norm(AUTO_PARAM) then auto_idx = p end
  end
  return idx, auto_idx
end

local function rescan(master)
  if state.fx then
    local guid = reaper.TrackFX_GetFXGUID(master, state.fx)
    if guid and guid == state.guid then return end
  end

  state.fx, state.guid, state.idx, state.auto_idx = nil, nil, {}, nil

  local fx, name, where = find_meter(master)
  if not fx then
    set_status("no_meter")
    return
  end

  msg("")
  msg(string.format("ReaperDeck Loudness Bridge: '%s' gefunden (%s, Index %d)",
      name, where, fx & 0xFFFFFF))
  local idx, auto_idx = map_params(master, fx)

  local found = 0
  for key, pname in pairs(OUT_PARAMS) do
    if idx[key] then
      found = found + 1
      msg(string.format("  -> %s = Param %d (%s)", key, idx[key], pname))
    else
      msg(string.format("  !! %s nicht gefunden (%s)", key, pname))
    end
  end

  if auto_idx then
    local _, fval = reaper.TrackFX_GetFormattedParamValue(master, fx, auto_idx)
    msg(string.format("  '%s' steht auf: %s", AUTO_PARAM, fval))
  end

  if found == 0 then
    set_status("no_params")
    return
  end

  state.fx, state.guid = fx, reaper.TrackFX_GetFXGUID(master, fx)
  state.idx, state.auto_idx = idx, auto_idx
end

local last_t, last_scan, seq = 0, -1e9, 0
local silent_since, hinted = nil, false

local function loop()
  local now = reaper.time_precise()
  if now - last_t >= INTERVAL then
    last_t = now
    local master = reaper.GetMasterTrack(0)

    if not state.fx or now - last_scan >= RESCAN_INTERVAL then
      last_scan = now
      rescan(master)
    end

    if state.fx then
      local m_val = nil
      for key, p in pairs(state.idx) do
        local v = reaper.TrackFX_GetParam(master, state.fx, p)
        -- Der Meter liefert bei Stille Werte unter -100 (z. B. -217.3): begrenzen
        if key ~= "lra" and v < -100 then v = -100 end
        set(key, string.format("%.1f", v))
        if key == "lufs_m" then m_val = v end
      end
      seq = seq + 1
      set("lufs_seq", tostring(seq))
      set_status("ok")

      local playing = (reaper.GetPlayState() & 1) == 1
      if playing and m_val and m_val <= -99.9 then
        silent_since = silent_since or now
        if not hinted and now - silent_since > 3 then
          hinted = true
          msg("")
          msg("Hinweis: Es wird abgespielt, aber LUFS-M bleibt bei -100.")
          msg("Evtl. im Meter '" .. AUTO_PARAM .. "' einschalten (z. B. 'all').")
        end
      else
        silent_since = nil
      end
    end
  end
  reaper.defer(loop)
end

local _, _, sec, cmd = reaper.get_action_context()
reaper.SetToggleCommandState(sec, cmd, 1)
reaper.RefreshToolbar2(sec, cmd)

reaper.atexit(function()
  set("lufs_status", "stopped")
  reaper.SetToggleCommandState(sec, cmd, 0)
  reaper.RefreshToolbar2(sec, cmd)
end)

msg("ReaperDeck Loudness Bridge gestartet.")
loop()
```

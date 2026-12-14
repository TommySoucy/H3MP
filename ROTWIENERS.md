# Rotwieners support (experimental)

- The player with the lowest ID in the Rotwieners scene (the host, if present) spawns enemies, turrets and loot. Spawn zones take every player's position into account. Everything spawned is synced like any other H3MP object.
- Quest NPCs are spawned locally for every player and are not synced, so everybody can talk to them.
- Quest and world progress (Rotwieners flags) is shared. When players meet in the scene their flags are merged (highest value wins), and every later change is sent to the others. Personal inventory (meat cores, herbs, banger junk) stays personal.
- Nest tendrils and cores, destroyable objects and jammers are synced.

Config (file `BepInEx/config/VIP.TommySoucy.H3MP.Rotwieners.cfg`, section `Rotwieners`):

- **ShareQuestProgress** (default true): share flags between players.
- **SaveProgressInMultiplayer** (default true): write the shared progress into your own save. Set to false to keep your save untouched while playing with others.
- **VerboseLogging** (default false): log every synced flag and event.

Known limitations: damage to nest nodules before they are destroyed, crates and herb plants are not synced (each player can loot their own copy); the ending sequence runs locally.

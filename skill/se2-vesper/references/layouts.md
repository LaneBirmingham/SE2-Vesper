# Hotbar layouts by ship role

Starting points to adapt with the pilot. Page 1 holds what is used every flight; page 2+ holds situational controls.
Slot numbers are `PAGE.SLOT`; slot 10 is the 0 key. Check what exists first (`vesper info`): skip slots for
blocks the ship does not have and close the gaps.

Groups to create first (a block can only be in one group; use subgroups for directions):
`Thrusters/<Direction>` (from `suggest`), `Lights`, `Batteries`, `Hydrogen Tanks`, `Connectors`, `Landing Gear`,
`Drills`, `Grinders`, `Welders`, `Weapons`, `Turrets`, `Doors`, `Cargo`.

## Miner (drills)

This is the order `vesper suggest` uses (pairs stay on one page).

| Slot | Tile |
|------|------|
| 1.1 | tool `type=drill` (fire drills with left mouse) |
| 1.2 | toggle `Lights` Powerable.Enabled |
| 1.3 | button `Connectors` Connector.Connect |
| 1.4 | button `Connectors` Connector.Disconnect |
| 1.5 | button `Landing Gear` Magnetic.Lock |
| 1.6 | button `Landing Gear` Magnetic.Unlock |
| 1.7 | set `Batteries` ResourceContainer.Mode = Charge (docked; shows as "Fill") |
| 1.8 | set `Batteries` ResourceContainer.Mode = Auto (undocking) |
| 1.9 | toggle `Thrusters/Up` Powerable.Enabled (lift thrusters off in space saves fuel) |
| 1.10 | free (pilot's choice, e.g. toggle `Drills`) |
| 2.1 | set `Hydrogen Tanks` ResourceContainer.Mode = Charge |
| 2.2 | set `Hydrogen Tanks` ResourceContainer.Mode = Auto |

## Salvager (grinders) / Builder (welders)

Same as the miner with tool `type=grinder` or `type=welder` on 1.1. For a welder ship use 1.10 for
`toggle Welders Powerable.Enabled`.

## Hauler (cargo)

Same as the miner without the tool: shift everything one slot left (lights on 1.1 ... lift on 1.8) and put the
hydrogen tank pair on 1.9/1.10.

## Fighter

| Slot | Tile |
|------|------|
| 1.1 | tool `type=gatling` (or another weapon kind) |
| 1.2 | tool `type=rocket` |
| 1.3 | toggle `Turrets` Powerable.Enabled |
| 1.4 | toggle `Lights` |
| 1.5 | set `Thrusters` Thrust.ControlPanelThrustOverride = 0% (clear overrides) |
| 1.6 | button `Connectors` Connect |
| 1.7 | button `Connectors` Disconnect |

## Docking pattern

Docking is usually: connect, lock gear, batteries to Charge, tanks to Charge. Undocking reverses it. Put the pairs
next to each other so the pilot can sweep 3-4-5-6 then 7-8. A timer block or event controller in the ship can chain
these; bind its `Timer.Start` button if present.

## Button panels and seats

`vesper info` lists every controller. Use `"controller": "<ref>"` in the spec (or `--controller <ref>`). Typical
button panel: hangar doors (`Door.Open`/`Door.Close` on a `Hangar Doors` group), lights, connector.

# Reserved slots

`GUID` in a slot of `entry_list.ini` reserves it for the listed drivers (SteamID64, several separated by `;`, e.g. for a driver swap). Without `GUID` the slot is open.

```ini
[CAR_3]
MODEL=my_car
SKIN=red
GUID=76561198000000001;76561198000000002
```

- Everybody else is refused (no free slot), also admins.
- Who asks for the car model gets the own reserved slot first (the one shared with the fewest drivers), then an open one. An own [spectator slot](spectator-slot.md) comes after an own car.
- No space before a `;`: ` ;` starts a comment, as everywhere in the file.
- A part that cannot be read is ignored with a warning in the log. If nothing can be read, the slot stays reserved and nobody gets it. In a spectator slot an unreadable `GUID` stops the server at the start.
- Content Manager sees through `/JSON|<guid>` and `/api/details?guid=<guid>` which slots a player can take.
- While AI traffic uses the slot (`AI=auto`), it makes way for the driver as in any other slot. A slot with `AI=fixed` is closed for its drivers too.
- After a lost connection the slot is free again when the server has noticed the loss, up to about 15 s later. Until then the driver is refused unless another slot is open to them.
- A reservation opens no closed session, except for a spectator slot.
- `LOCKED_ENTRY_LIST` of `server_cfg.ini` is not read: slots without `GUID` are open to everybody. For a closed field every slot needs a `GUID`.

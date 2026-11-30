# Move The Taxi (MTT)

Move The Taxi changes how taxi stands work. Instead of a crowd of taxis queuing at one stand while another stand has passengers waiting, idle taxis are kept in check and sent where they are needed.

## What it does

- **Fewer idle taxis per stand.** Each stand keeps only a few taxis when nobody is waiting, so taxis no longer pile up and block the road. Stands with a bay and stands on a driving lane can use different reserves.
- **Passenger-based capacity.** A stand may hold one more taxi for every 4 passengers waiting there, so busy stands still get enough taxis.
- **Extra idle taxis leave.** Once a taxi has stood idle longer than the timeout (10 in-game minutes by default), it leaves if the stand holds more taxis than its reserve.
- **Idle taxis move to where they are needed.** A taxi that has been idle for a while can be sent to a stand that has passengers waiting, or to an empty stand, if it is within reach and its depot serves that district.
- **Starved stands ask again sooner.** A stand that keeps failing to get a taxi backs off less, so it is not left waiting for hours (capped at 20 in-game minutes by default).
- **Stands with passengers come first.** Taxis are dispatched to stands with waiting passengers before empty ones.

## Good to know

- **It is safe to switch off.** The **Enable mod** option returns the unmodified base game behaviour immediately.
- **Keep reserve at 0 on driving lanes.** Taxis waiting on a normal lane block traffic, so the default for stands without a bay is 0. Stands with a bay keep 3 by default, which is also the base game's value and the most the mod allows.
- **It follows the in-game clock.** Idle timeouts are measured in in-game minutes, and the mod measures the day length itself, so it still works when another mod changes how long a day is.

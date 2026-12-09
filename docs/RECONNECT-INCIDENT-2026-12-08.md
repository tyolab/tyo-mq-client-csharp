# Reconnect bug: a broker restart silently kills a busy publisher (incident 2026-12-08)

**For the agent picking this up.** This is a client bug in this repo, confirmed by reproduction with
the exact binaries the production gateways run. It cost the trading fleet 5 h 15 min of live prices
on 2026-12-08 (cTrader gateways on ts2, a live gold position unmanaged). Fix it in BOTH code lines:
the 0.2.x line that is deployed (`libraries/tyo-mq-client-csharp.dll` in tyostocks-datacollector is
`0.2.2+4363a2d`), and the 2.0.0 line on `master`. The reproduction lab is in `lab/reconnect-restart/`
and takes about two minutes per run; a fix is done when the lab passes against both broker versions
named below.

## What production saw

- tyo-mq on bigdata restarted twice, 16:46:49 and 16:47:59 AEST (1.4.0 → 1.12.11 upgrade).
- All gateways re-registered (`Producer joined: name='tyosis-data'` on the broker within a second of
  each restart). The three cTrader gateways kept logging live quotes and "Health check: Subscriber
  connected" for the next five hours, but none of their PRODUCE frames reached the broker.
- Restarting the consumers (tyostocks servers) did nothing. `systemctl restart tyosis-gateway@…` at
  22:03 fixed it instantly.
- Gateways that were idle at the restart (IBKR: no quotes at that hour; CommSec: ASX closed) kept
  working.

## Root cause, 0.2.x line (deployed)

`tyo-mq-client-csharp/Socket.cs` at `4363a2d`:

- `send_message()` — when `!socket.Connected` it builds a `futureFunc` and calls
  `this.connect(futureFunc, -1)`. `connect()` sees the `SocketIO` object already exists, skips
  creation, then `await socket.ConnectAsync()`. So **every `produce()` issued while the broker is
  down starts another `ConnectAsync()` on the same `SocketIO` instance**, concurrently with
  SocketIOClient 3.0.6's own auto-reconnect. In the lab, a 1.2 s restart gap produced 74 such calls.
- The library's own reconnect succeeds, `OnConnected` fires, `on_connect()` re-sends PRODUCER (the
  broker logs the join) — and 3 ms later that connection is torn down by one of the competing
  `ConnectAsync()` calls (broker: `Producer disconnected`). The process ends with **no TCP socket to
  the broker at all**, while `this.connected` stays `true` and `produce()` keeps calling
  `socket.EmitAsync` with no exception. Nothing is logged.
- `futureFunc` (the queued frame) is never invoked either: `connect()` only wires `callback` into
  `OnConnected` when it creates the socket, so the queued message is lost silently.
- The `"reconnect"` handler (`socket.On("reconnect", …)`) is dead code: that is a server event name,
  not a SocketIOClient lifecycle event. `on_reconnect()` never runs.
- Also observed in the lab trace, harmless but noisy: `_handle_response` deserialises every inbound
  event into `Dictionary<string,string>` and throws `JsonException` on the broker's `SUBSCRIBE-TO-<id>`
  notice because `events` is an array ("Failed to get the message"). The publisher ignores that
  notice anyway (the listener was never wired in the constructor), but the exception is logged on
  every reconnect.

## Root cause, 2.0.0 line (`master`, `d04812f`)

Worse: there is no reconnect at all. `Transport/SocketIoConnection.cs` treats receive errors as
terminal ("fall through to disconnected state; receive errors are terminal"), fires `Disconnected`,
and nothing in `Client` or the `Compat` wrappers reconnects or re-registers. In the lab, after the
first broker restart every `produce()` throws
`WebSocketException: The WebSocket is in an invalid state ('Aborted')` forever. Do not move the
datacollector to 2.0.0 until this is fixed.

## Required behaviour (acceptance criteria)

1. After the broker goes away and comes back, the client reconnects on its own with backoff, re-sends
   its PRODUCER / CONSUMER registration and (for subscribers) its SUBSCRIBE frames, and resumes
   delivery. This must hold when `produce()` is being called continuously during the outage, and
   across at least two restarts in a row.
2. `produce()` while disconnected must never start a connection attempt. Either drop the frame and
   return `false`, or queue a bounded number and flush on reconnect. Document which.
3. `connected` must reflect the real transport state. A caller polling it (the datacollector health
   check does) must see `false` while the socket is gone.
4. A reconnect attempt already in progress must make further `connect()` calls a no-op (a gate or a
   single `Task` that callers await).
5. No exception may be logged for the broker's `SUBSCRIBE-TO-*` notice; parse it or ignore it cleanly.
6. Keep the public surface the datacollector uses unchanged: `new Publisher(name, eventDefault, host,
   port)`, `register(callback)`, `produce(data, eventName)`, `on("connect", …)`,
   `send_identification_info()`, `connected`, `new Subscriber(name, host, port)`, `subscribe(...)`.

## Reproduction lab (`lab/reconnect-restart/`)

Scenario: broker up → Node consumer subscribed to `tyosis-data` (26 events, like a tyostocks server)
→ C# publisher producing every 20 ms → broker restarted (1.2 s gap) → wait → restarted again → the
consumer prints receipts per second and the broker log shows joins/disconnects.

```
cd lab/reconnect-restart
# the client as deployed (0.2.2 DLLs): reproduces the bug
dotnet build -c Release -p:Deployed=true -o pub/bin/Release-deployed pub/pub.csproj
# the client from this repo's source (2.0.0 or your fix)
dotnet build -c Release pub/pub.csproj

# deployed 0.2.2 client against the current broker (1.12.11): reproduces the bug
PUB_DLL=pub/bin/Release-deployed/pub.dll ./run-lab.sh deployed /data/tyolab/node/tyo-mq 17999 20
# source build (2.0.0 or your fix)
./run-lab.sh source /data/tyolab/node/tyo-mq 17999 20
DEBUG=debug ./run-lab.sh trace /data/tyolab/node/tyo-mq 17999 70        # with the client's own trace
INTERVAL_MS=3000 ./run-lab.sh idle /data/tyolab/node/tyo-mq 17996 20    # idle publisher: survives today
```

To test against the broker the fleet ran before the upgrade, make a worktree of tyo-mq at `8645c21`
(1.4.0), symlink its `node_modules` to the main checkout's, and pass that directory instead. The bug
reproduces identically on both, which is how we know it is the client.

The consumer is the Node client at `/data/tyolab/node/tyo-mq-client` (0.2.4). Each run leaves
`run-<label>/{broker,consumer,pub,timeline}.log` and prints a summary.

What a PASS looks like: after each `RESTART-n broker back` line the broker log shows a fresh
`Producer joined: name='tyosis-data'` that is NOT followed by a `Producer disconnected`, the socket
snapshot shows one ESTAB connection from the publisher pid, and the consumer's `RX … count=` returns
to about 48 per second. What the bug looks like (run of 2026-12-08 22:42): join then disconnect 3 ms
apart, empty socket snapshot, `count=0` for the rest of the run, publisher still printing
`[pub] sent seq … connected=True`.

## After the fix

- Bump 0.2.x to 0.2.3 (or whatever the line's next number is), rebuild the DLL, and hand it to the
  tyostocks lane: the datacollector links `libraries/tyo-mq-client-csharp.dll` (symlink to a versioned
  file) on ts2, gateway2 and watch1; every gateway process must be restarted to pick it up, outside
  market hours and announced in Parley `trymq` first.
- Until then the operating rule (recorded in tyostocks `docs/mq-broker-cutover.md`) is: after any
  broker restart, restart `tyosis-gateway@*` on all three hosts and confirm "Indicators updated for
  fx:" resumes in the servers' logs.

Evidence trail: bigdata `journalctl -u tyo-mq` 2026-12-08 16:46–22:05; ts2 `logs/server-4.out.20261208-2120`
(fx indicator updates stop at 16:48, none until the 22:04 gateway restart); lab runs in the tyo-mq
lane's session of 2026-12-08 22:38–22:52 AEST.

## Status 2026-12-09 (both lines fixed: 0.2.4 and 2.0.1)

Corrections to the above, found while fixing:

- The deployed DLL is the file `libraries/tyo-mq-client-csharp.0.2.3.dll` in the datacollector (the symlink's target). It is
  stamped `0.2.2+4363a2d` but was built from the tree that became `3d98a48` ("fixes for large chuck message") before its
  version bump: its `produce()` always goes through `JsonSerializer`, which `4363a2d`'s does not. A build of `4363a2d` puts
  a different `message` on the wire. The fix is therefore based on `3d98a48` and ships as **0.2.4** (0.2.3 is taken).
- `d04812f` is not a commit of this repo; `master` was at `b38c4d3` when this was written.

The fix: branch `fix/0.2.x-reconnect` (from `3d98a48`). `send_message()` drops the frame while the socket is down (returns
`false`, counted in `dropped`, one log line per outage) and never connects; `connect()` only connects when it created the
socket; `connected` is the real transport state; the lifecycle events are wired; `_handle_response` takes any JSON object.
`produce()` stays `void` (binary compatibility with the datacollector).

Lab results (this directory's runner, plus `run-sub.sh` for the subscriber side, added 2026-12-09):

| client | broker | publisher after restart 1 / 2 | subscriber after restart 1 / 2 |
|---|---|---|---|
| deployed (0.2.2 stamp) | 1.12.11 | dead / dead (join, disconnect 7 ms later, no socket) | recovers / recovers (it is idle) |
| 0.2.4 | 1.12.11 | ~48 per s / ~48 per s, one ESTAB socket | ~10 per s / ~10 per s |
| 0.2.4 | 1.4.0 | ~48 per s / ~48 per s, one ESTAB socket | not run |
| 2.0.1 (source) | 1.12.11 | ~48 per s / ~48 per s, one ESTAB socket | ~10 per s / ~10 per s |
| 2.0.1 (source) | 1.4.0 | ~48 per s / ~48 per s, one ESTAB socket | not run |

To run a 0.2.x build through the lab: build the library in its worktree, copy its DLL with the two dependency DLLs into a
directory, then `dotnet build -c Release -p:Deployed=true -p:DeployedDir=<dir> -o pub/bin/Release-fixed pub/pub.csproj`.

The 2.x fix: branch `fix/2.x-reconnect`. `SocketIoConnection` reconnects by itself on a fresh websocket (1 s doubling to
5 s, for ever; `AutoReconnect = false` turns it off), with ONE connect loop that `ConnectAsync()` callers await; a link
silent for longer than the server's ping interval + timeout is treated as dead; an emit while disconnected is dropped
and counted (`Dropped`, `TryEmit` says so), never queued. `Client` replays its session on every connection: the token,
the PRODUCER / CONSUMER identities (`Identify`), then every SUBSCRIBE (`SubscribeRaw`). The compat `register()` no longer
throws when the broker is away at start: it returns and the client keeps trying. Version 2.0.1.

To run the subscriber scenario against a source build: `dotnet build -c Release -p:DeployedDir=<library bin dir> -o
sub/bin/source sub/sub.csproj`, then `./run-sub.sh sub-source <broker dir> sub/bin/source/sub.dll`.

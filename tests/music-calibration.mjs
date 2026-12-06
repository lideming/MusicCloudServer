// Run against a local Kestrel test instance: WS_URL=ws://localhost:5000/api/ws
// WS_TOKEN=<test account's login token> node --test tests/music-calibration.mjs
import { test } from "node:test";
import assert from "node:assert/strict";

async function client(t, token = process.env.WS_TOKEN) {
  const socket = new WebSocket(process.env.WS_URL);
  t.after(() => socket.close());
  await new Promise((resolve, reject) => {
    socket.onopen = resolve;
    socket.onerror = reject;
  });
  const pending = new Map();
  const listeners = new Map();
  const nextEvent = (name) => new Promise((resolve) => listeners.set(name, resolve));
  let id = 0;
  socket.onmessage = ({ data }) => {
    const reply = JSON.parse(data);
    if (reply.cmd === "event" && listeners.has(reply.event)) {
      listeners.get(reply.event)(reply.data);
      listeners.delete(reply.event);
    }
    if (pending.has(reply.queryId)) {
      pending.get(reply.queryId)(reply);
      pending.delete(reply.queryId);
    }
  };
  const send = (cmd, args = {}) =>
    new Promise((resolve) => {
      pending.set(++id, resolve);
      socket.send(JSON.stringify({ cmd, queryId: id, ...args }));
    });
  const login = await send("login", { token: `Bearer ${token}` });
  assert.equal(login.resp, "ok");
  return { send, nextEvent, clientId: login.clientId };
}

test("same-account devices relay room invitations and never displace an occupied player", {timeout: 10000}, async t => {
  const [a, b] = await Promise.all([client(t), client(t)]);
  await a.send("listenEvent", {events: ["client-command-result"]});
  await b.send("listenEvent", {events: ["client-command"]});
  const invite = b.nextEvent("client-command");
  const request = (sender, action) => sender.send("clientCommand", {targetClientId: b.clientId, command: action});
  const ack = await request(a, {action: "inviteToRoom"});
  assert.equal(ack.resp, "ok");
  assert.equal((await invite).fromClientId, a.clientId);
  const roomId = (await b.send("lt.create")).room.roomId;
  const answer = a.nextEvent("client-command-result");
  await b.send("clientCommandResult", {targetClientId: a.clientId, commandId: ack.commandId, ok: true, roomId});
  assert.equal((await answer).roomId, roomId);
  const join = b.nextEvent("client-command");
  assert.equal((await request(a, {action: "joinRoom", roomId})).resp, "ok");
  assert.equal((await join).command.roomId, roomId);
  assert.equal((await request(a, {action: "joinRoom"})).reason, "bad_arg");
  if (process.env.WS_OTHER_TOKEN) {
    const other = await client(t, process.env.WS_OTHER_TOKEN);
    assert.equal((await request(other, {action: "inviteToRoom"})).reason, "client_not_found");
  }
  assert.equal((await a.send("lt.join", {roomId, onlyIfFree: true})).room.members.length, 2);
  assert.equal((await a.send("lt.join", {roomId, onlyIfFree: true})).room.members.length, 2);
  const another = (await b.send("lt.create")).room.roomId;
  assert.equal((await a.send("lt.join", {roomId: another, onlyIfFree: true})).reason, "already_in_room");
  assert.equal((await a.send("lt.get")).room.roomId, roomId);
  assert.equal((await a.send("lt.join", {roomId: another})).room.roomId, another);
});

test(
  "music compensation uses signed residuals, confirms a second capture and preserves the prior result on failure",
  { timeout: 15000 },
  async (t) => {
    const [a, b, outsider] = await Promise.all([client(t), client(t), client(t)]);
    const playback = { nowPlaying: { trackid: 7 }, paused: false, positionSec: 1, playbackRate: 1 };
    const roomId = (await a.send("lt.create", { initialState: playback })).room.roomId;
    await b.send("lt.join", { roomId });
    const snapshot = async () => (await a.send("lt.get")).room;
    const delays = async () => (await snapshot()).members.map((m) => m.syncDelayMs);
    let calibrationId;
    const begin = async () => {
      calibrationId = crypto.randomUUID();
      assert.equal((await a.send("lt.musicStart", { roomId, calibrationId, revision: 1 })).resp, "ok");
    };
    const ready = async (round, values) => {
      for (const [i, c] of [a, b].entries()) {
        assert.equal(
          (await c.send("lt.musicReady", { calibrationId, round, delayMs: values[i] })).resp,
          "ok",
        );
      }
    };
    const measure = (round, lagsMs, sender = a) =>
      sender.send("lt.musicMeasure", { calibrationId, round, lagsMs });
    await begin();
    assert.equal((await measure(1, [0, 100])).resp, "fail"); // not all ready
    assert.equal((await outsider.send("lt.musicCancel", { calibrationId })).resp, "fail");
    await ready(1, [0, 0]);
    assert.equal((await measure(1, [0, 100], b)).resp, "fail"); // only the listener
    assert.equal((await measure(1, [0])).resp, "fail");
    assert.equal((await measure(1, [-137, -37])).resp, "ok");
    assert.deepEqual(await delays(), [0, 0]); // never publish a provisional delay
    await ready(2, [100, 0]);
    await measure(2, [-170, -168]);
    assert.deepEqual(await delays(), [100, 0]);
    // Actual path changed direction. +120 ms remaining on A with an existing
    // 100 ms delay requires removing it AND adding 20 ms on B.
    await begin();
    await ready(1, [100, 0]);
    await measure(1, [120, 0]);
    await ready(2, [0, 20]);
    await measure(2, [-2, -3]);
    assert.deepEqual(await delays(), [0, 20]);
    const stamp = (await snapshot()).calibratedAt;
    await begin();
    await ready(1, [0, 20]);
    await measure(1, [0, 60]);
    await ready(2, [40, 0]);
    await measure(2, [10, 40]);
    assert.deepEqual(await delays(), [0, 20]);
    assert.equal((await snapshot()).calibratedAt, stamp);
    await begin();
    await ready(1, [0, 20]);
    await measure(1, [0, 60]);
    await ready(2, [40, 0]);
    await measure(2, [0, 0]);
    // A participant stopped just before receiving the success broadcast.
    await b.send("lt.musicCancel", { calibrationId });
    assert.deepEqual(await delays(), [0, 0]);
    await begin();
    await ready(1, [0, 0]);
    await measure(1, [0, 60]);
    await ready(2, [60, 0]);
    await a.send("lt.updateState", { ...playback, positionSec: 30 });
    assert.equal((await measure(2, [0, 0])).resp, "fail");
    assert.equal((await snapshot()).calibratedAt, null);
  },
);

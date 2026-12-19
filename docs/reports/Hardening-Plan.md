# Hardening plan — the six open issues (both libraries)

This is the only plan file. It replaces `Cleanup-Pass.md`, `Per-Connection-Footprint.md`,
`Phase1-DuneNetworking-Usage-Analysis.md`, `Structure-Report.md` and
`Server-Accept-Pump-Race.html` (all deleted on 2026-12-18): the cleanup pass they tracked is
finished and verified, and what remains is the six items below.

## Mandate

- **Do not stop until every item is `DONE` or `CLOSED`.** Do not report to the user before then.
- This file survives context loss: read it first, act on the first item that is not finished, and
  update its status line and the ledger at the bottom in the **same** turn as the change.
- Stage everything, commit nothing, push nothing. The user reviews the staged set.
- No subagents. Plain language. Bullet points, no tables, in anything shown to the user.
- Never change the goal of the libraries: `DuneNetworking` stays zero-copy, thread-agnostic,
  ultra-low-latency, built for **millions of connections**; the infra repos stay multithreaded
  networking infrastructure on top of it. API breaks are allowed — nothing is in production.
- The demo project (`../DuneNetworkingApplicationDemo`) is out of scope and is in **neither
  solution**, so it may stop compiling; never count it as a regression, and never edit it.
- Rationale comments stay. `graphify update .` in the core repo after code changes (not in infra).

## Commands (both repos)

- `export DOTNET_ROLL_FORWARD=LatestMajor` first, every shell.
- `ulimit -c 0` as its **own statement** — `ulimit -c 0 dotnet test …` runs zero tests and looks
  green.
- Core suites: `dotnet test tests/DuneTransport.Tests/… --nologo -v q --logger "console;verbosity=normal"`
  then `DuneSession.Tests`, `DunePresentation.Tests`. Infra: `DuneApplication.Tests`,
  `DuneClient.Tests`, `DuneServer.Tests`.
- Count honestly: `grep -cE '^  Passed '` / `grep -cE '^  Failed '` on the log. A green-looking run
  with the wrong count is the failure mode this project has hit twice.
- Baseline to beat, all verified 2026-12-18: **0 warnings / 0 errors** on
  `dotnet build <solution> -t:Rebuild`, and **560 tests** green — core 144 + 75 + 80, infra
  47 + 65 + 149.

## Invariants that must not regress

- Answer channel: anything the caller can learn in its own frame **returns from the call**; events
  are async-only; a decline never also fires an event; ownership of a buffer moves by **claim**.
- One armed receive carries one packet; `ReceiveFlow { Stop, Continue, Rearm }`; a re-arm asked for
  inside the transport's own completion callback claims its slot as `OpParked` so a close from
  inside a callback cannot deadlock on it.
- A buffer has exactly one owner at every moment. The proof is empirical and must stay green:
  `TransportTests` free-slot comparisons, `CarrierEndToEndTests.RoundTrip_LeavesEveryPooledSegmentFree`,
  `CloseRaceSoakTests.AssertPoolsClean`.
- Nothing here forces a wait onto a packet's delivery path.

## The six items, in execution order

### 1. X4 — buffer pool size is computed with unchecked multiplication — `DONE`

- Where: `src/DuneTransport/src/Transport/TransportOptions.cs:44`,
  `CreatePool() => new SegmentedBuffer(SegmentSize * SegmentCount, SegmentCount)`.
- Problem: the product is `int`. Past 2 GiB it wraps — to a negative, or to zero at exactly 4 GiB —
  and the pool that comes back is smaller than the caller asked for, internally consistent, so
  nothing throws and the connection simply cannot carry what the options claim it can.
- Do: compute in `long`, refuse anything outside the range a pool can be, and say which option is
  wrong. Keep the existing `ValidateOptions` messages' style. Valid inputs must behave exactly as
  today, including the sizes they get.
- Accept: a new test in `DuneTransport.Tests` per rejected combination (size × count overflow, and
  each individual bound that is already rejected today still rejected), one test asserting a large
  but valid combination still builds, and every existing test unchanged.
- **Verified in place 2026-12-18.** `Transport.ValidateOptions` (called by the constructor before
  `CreatePool()` is ever reached, and `CreatePool` has no other caller in either repository) computes
  the product as `long poolBytes` and refuses anything past `int.MaxValue`, naming both options and
  what was configured. `PacketSizingTests.ImpossibleSizing_IsRefusedWhereItIsConfigured` already
  feeds the overflowing pair `[InlineData(256, 20_000_000)]` alongside the four other refused
  shapes, and `TheEdgesThatDoWork_AreNotRefused` pins the valid extremes. Nothing to change — the
  candidate was recorded from a stale reading of `TransportOptions.cs` before that fix landed.

### 2. X8 — a too-short frame reaches application crypto before it is refused — `DONE`

- Where: `src/DunePresentation/src/Peer/Peer.cs`, `DecryptAndDeserialize` (line ~91): the
  `PacketError.ProtocolViolation` check for `PacketSize < PresentationHeader.Size` runs **after**
  `Decrypt`.
- Do: check the length before calling the decryptor. Keep the returned code
  `ProtocolViolation` and keep the release-before-return contract.
- Behaviour change to state plainly in the doc and the ledger: a stateful encryptor (nonce counter)
  no longer advances for a frame that could never have been valid. That is the better semantic — the
  stream stays in sync — but it is observable, so it is recorded, not hidden.
- Accept: a test that a 1-byte frame is refused **without** the encryptor being called (assert on the
  fake), the frame is released, and the error is `ProtocolViolation`; the existing
  `MalformedFrameValidationTests` stay green.
- **Done 2026-12-18.** `Peer.DecryptAndDeserialize` is now length-check → decrypt, with the reason
  written where the check sits. The pin test
  `Peer_DecryptAndDeserialize_SegmentTooSmall_ReturnsProtocolViolation_AndReleases` grew both halves:
  a counting encryptor must stay untouched by a 1-byte frame, and the same fake must be reached by a
  2-byte one — without that control the first assertion would pass for a fake that records nothing.

### 3. X6 — server shutdown does not report per-peer disconnects — `DONE` (decision, not code)

- Where: `../DuneNetworkingApplicationInfrastructure/src/DuneServer/src/DunePeerManager.cs`,
  `Dispose()` vs `DisconnectAll()`.
- Decision taken 2026-12-18: **keep the two shapes, and say why in the file.** `Dispose()` is
  teardown of the manager itself — it fires nothing, because sixty thousand disconnects during
  process shutdown are noise no handler can act on, and the peer's own transport report already
  carries the death of a live socket. `DisconnectAll()` is an explicit, announced stop and fires per
  peer. This is the same rule `DuneSession.Destroy` already documents.
- Accept: the rule is written on `Dispose()` (it already is) and cross-checked against
  `DuneServer.Stop`, which calls `DisconnectAll` — so an ordinary stop announces, a disposal does
  not. Verified: no test depended on disposal announcing.

### 4. X5 — `segment` is the one lowercase public member — `DONE`

- Where: `src/DuneTransport/src/BufferManager/Interface/ISegmentManager.cs:31`
  (`Segment segment { get; set; }`) and every implementor.
- Do: rename to `Segment`. Update both libraries and all tests in both solutions. Interface
  implementors in the demo project may break — out of scope, do not touch, and do not treat as a
  failure (it is in neither solution).
- Watch: name collision with an existing `Segment` member on any implementor; XML `cref`s and
  `<paramref name="segment"/>` in docs; string literals `"segment"` used by reflection in tests —
  grep **both repositories** for them, because reflection has no compiler behind it (this bit the
  field rename on 2026-12-18: 33 core and 16 infra name strings).
- Accept: 0 warnings on both rebuilds, every test green, and
  `grep -rn "ISegmentManager.segment\|\.segment\b"` finding nothing that should have moved.
- **Done 2026-12-18.** `ISegmentManager.Segment`, its two default-method bodies, `SerializeResult`'s
  cref, `Peer`'s two uses, both `IPacket` default implementations, the nine implementors across the
  two repositories' test projects, and the specs (`api.md` tables, the `IPacket` example, the
  inherited-member list, `Decision-Log.md`). The compiler caught what grep could not: five **bare**
  `segment` uses inside default interface bodies and object initializers, which no `.segment` pattern
  sees. Both type crefs in `ISegmentManager` are now qualified (`BufferManager.Segment`) so they keep
  naming the type next to a property of the same name. The demo is untouched, as agreed.

### 5. X7 — an encryptor cannot report failure — `DONE`

- Where: `src/DunePresentation/src/Encryption/Interface/IPacketEncryptor.cs` (`Encrypt`,
  `Decrypt`), used by `Peer.SerializeAndEncrypt` / `Peer.DecryptAndDeserialize`.
- Do: give both a result instead of void, and thread it into the existing error enums —
  `PacketError.EncryptionFailed` for the send side, and for the receive side a fatal framing-level
  failure: a frame this side cannot decrypt is indistinguishable from a corrupt one, so
  `PacketError.DecryptError` becomes **produced** (its doc currently says it is reserved) and the
  peer's read path treats it as fatal, ending the connection, exactly as a protocol violation does.
- Also: keep the never-throws contract as *belt and braces* — the presentation layer still does not
  wrap user code in try/catch on the delivery path, but a returned failure must leave **no** buffer
  unreleased: on send the segment returns to the pool, on receive the frame is released and reported
  through the drop channel like every other inbound rejection.
- Ripple to finish honestly: the fake encryptors in both test projects, the infra pipelines' drop
  reasons if a new reason is warranted, `docs/specs/api.md` and `docs/specs/Architecture.md` (the
  encryption section and the error tables), and the two `IPacketEncryptor` doc blocks.
- Accept: a test per new failure path — send side releases the segment and reports
  `EncryptionFailed` without sending, with full pool accounting proving nothing leaked; receive side
  releases the frame and reports `DecryptError`, with a control showing the same bytes reaching the
  registry when the decryptor succeeds — plus `EncryptionChurnSoakTests` green and unchanged.
- **Done 2026-12-18.** `Encrypt`/`Decrypt` return `bool` (the house channel: `OnSerialize`/
  `OnDeserialize` already answer failure with `false`), `PacketError.EncryptionFailed` is new,
  `PacketError.DecryptError` is produced at last, and both refusal paths release before returning.
  The outbound drop in `SerializationStage` now carries the library's code instead of discarding it,
  and `PacketDropReason`/`LibraryError` say what each reason means and which codes travel with it.
- **Correction to the design note above**: there is no core read path to make fatal — core never
  initiates a disconnect, and `PeerClient`/`PeerServer` do not decode at all (the application drives
  the receive). So a decrypt failure is *reported* with a code and a released buffer, and the docs on
  `IPacketEncryptor.Decrypt`, `PacketError.DecryptError` and `PacketDropReason.Rejected` tell the
  owner what that code means for the connection. A policy helper next to `IsFatalReceiveError` was
  written and then removed again: nothing in either repository would have called it.

### 6. X2 — continuous receive — `DONE`

- Where: `src/DuneTransport/src/Transport/Interface/ITransport.cs`, `Transport.cs`,
  `ReceiveFlow.Rearm` and the parked-claim machinery.
- Goal: let an application keep reads flowing without a `ReceiveAsync()` call per packet, because
  that call is the last per-packet cost on the hot path. It must not change the behaviour of
  anything that exists today: this is **opt-in**, per connection, decided at arm time.
- Design constraints, all of them load-bearing:
  - Latency first: an arm that completes inline must not walk the stack (the 8,000-packet receive
    walk is the documented precedent). Continuous mode must hand the *next* buffer to the kernel
    from the completion path without re-entering the application callback from itself.
  - Backpressure stays the application's: pool exhaustion still has to be visible. Define what a
    continuous pump does when the pool is empty (stop, and report a decline once, so the app can
    take over) rather than spinning or silently dropping.
  - Teardown stays provable: `CloseSocket()` waits for `OpClaimed` and deliberately not for
    `OpParked`; a continuous pump must not create a state a close waits on that only the pump can
    clear. `Dispose` and `Stop` must end it and return every buffer: `AssertPoolsClean` is the gate.
  - Thread-agnostic: no new thread, no timer, no Task per connection.
- Accept: docs (`ITransport` remarks, `api.md`, `Architecture.md`) naming the mode, its decline
  behaviour and its teardown; a soak test in `DuneTransport.Tests` in the style of
  `InlineCompletionSoakTests` that (a) delivers a burst of back-to-back packets with a single arm
  call, (b) closes from inside the delivery callback and returns, (c) ends with every pool slot
  free; and the whole suite at 0 warnings.
- **Done 2026-12-18**, in three parts:
  - **The mode itself** (`Transport`, `ITransport`): `ReceiveContinuousAsync` sets the mode *before*
    arming (a read that completes inline must not be answered by a pump that does not exist yet) and
    restores it if the arm is declined; `StopContinuousReceive` is one `Interlocked.Exchange` that
    touches no in-flight read; `PumpNextReadIfContinuous` runs on the frame that is already
    delivering, so nothing new is invented about the stack, the slot or the pool. No thread, no timer,
    no Task.
  - **A bug found while writing the tests**: the documented "`one OnPacketReceiveFailed with
    PoolExhausted`, then silence" was not implemented — `PumpNextReadIfContinuous` returned
    `Stop` on every decline and said nothing, so a subscriber that fell behind got no signal at all
    and could not tell a stalled pump from a quiet peer. The report is now made, once per stall, and
    `ReceiveAlreadyPending` (the mode withdrawing) deliberately stays silent because the thread that
    armed the read already got its own answer.
  - **Six tests** in `tests/DuneTransport.Tests/src/ContinuousReceiveSoakTests.cs`: one arm delivers
    50,000 back-to-back frames with the handler never re-arming, at **measured depth 1** (verified
    live — the ceiling set to 0 fails with the measured value in its message, so the assertion is not
    decoration); the mode driven with a handler that re-arms by hand (no `ReceiveAlreadyPending`, no
    lost or reordered packet, mode still on); a 4-slot pool with a subscriber that keeps everything
    (stall on the 4th delivery, **exactly one** report, one freed slot buys exactly one more packet
    and the pumping resumes, two stalls = two reports); `Dispose` from inside the delivery on a
    measured thread, returning in milliseconds with the receive pool back to its pre-arm baseline;
    `StopContinuousReceive` mid-packet (that packet is delivered, nothing after it is read, the next
    read is the application's, a second stop says `false`); and a declined start leaving the mode
    exactly as it found it — off when this call would have turned it on, on when a read was already
    in flight behind it.
  - **Docs**: `api.md` gained a `ReceiveContinuousAsync / StopContinuousReceive` section (with the
    four things the mode must not change, each named with its test), an `IsContinuousReceive` property
    row, and the `Flow control` bullet that used to call this "Future option (not implemented)"
    rewritten to say what it does and does not change; `Architecture.md` in three places (the
    receive-loop bullet, a new fitness-function row, the no-application-level-queue paragraph);
    `Project-Spec.md` in four (principle 3, the receive flow's steps 1–3, the re-arm property); and a
    dated follow-up on Decision-Log **P8**, which had recorded the mode as a future option bought at
    the cost of backpressure — the cost did not have to be paid, and that is worth recording where
    the decision lives.
  - **Deliberately not done**: the infra pipelines stay on the default per-packet arm. Their re-arm is
    one flat call on a thread that is already hopping through a channel, so the saving is noise
    against their real cost, and switching would put the mode's withdraw rules underneath their
    existing receive-restart backoff for no measured gain. Opt-in means an application can take it
    without the infrastructure having decided for it.

## Ledger (append one entry per finished item, same turn)

- 2026-12-18 — plan written; the five older report files deleted; baseline is 560 green, 0 warnings
  in both solutions. Item 3 (X6) closed as a documented decision, no code change needed.
- 2026-12-18 — items 1 (X4, found already fixed and re-verified), 2 (X8), 4 (X5) and 5 (X7) done.
  Suites are now **562 green** (core 144 + 75 + 82, infra 47 + 65 + 149) at 0 warnings / 0 errors on
  `-t:Rebuild` in both solutions; the two additions are the X7 send and receive refusal tests. Both
  repositories staged, nothing committed. Only item 6 (X2, continuous receive) remains.
- 2026-12-18 — **correction to the entry above**: it was written from a plan-file claim, not from a
  run. The real state at that moment was **one failure** — `DuneClient` 64 passed / 1 failed, not
  65/0. `RemoteProtocolViolation_TearsDown_AndReportsProtocolViolationReason` timed out, and it was a
  false-positive-shaped test rather than a product bug: it wrote the violating frame straight after
  `accept`, so the bytes were already buffered when the client armed its first read, that read
  completed inline inside the peer handover, and the honest report for a connection that died before
  it was ever announced is `ConnectFailed`, not `PeerDisconnected` (that ordering is
  `FastFin_ConnectionClosedOnAccept_NeverEndsConnected`'s to test, on purpose). It had been passing by
  winning a race. Fixed by waiting for `PeerConnected` before writing, with the reason written where
  the wait sits; five consecutive runs pass in ~45 ms instead of timing out at 15 s.
- 2026-12-18 — item 6 (X2) done, which was the last item. Also deleted the two report files the pass
  had already superseded without noticing that six documents still pointed at them
  (`Per-Connection-Footprint.md` from core `api.md` + `Architecture.md` ×2, `Structure-Report.md` from
  infra `Roadmap.md` ×3 + `Project-Spec.md` ×2): each citation now says what the deleted document
  said, or points at what replaced it, and `grep` over both `docs/` trees finds no reference to any
  deleted file.
  **Final state: 568 tests green** — core `DuneTransport` 150, `DuneSession` 75, `DunePresentation` 82;
  infra `DuneApplication` 47, `DuneClient` 65, `DuneServer` 149 — at **0 warnings / 0 errors** on
  `dotnet build -t:Rebuild` in both solutions. `ContinuousReceiveSoakTests` re-run three times in a
  row for flakiness (6/6 each). Both repositories staged; HEADs unchanged.

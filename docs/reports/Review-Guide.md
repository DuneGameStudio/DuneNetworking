# Review guide — the staged set

Nothing here is committed. This repo's staged set is **50 files**; the record of what changed and why
is `docs/reports/Hardening-Plan.md`, and the infrastructure repo that sits on top of it has its own
guide at `../../DuneNetworkingApplicationInfrastructure/docs/reports/Review-Guide.md`.

## Re-verify in one block

- `export DOTNET_ROLL_FORWARD=LatestMajor`, then `ulimit -c 0` as its **own** statement.
- `dotnet build DuneNetworking.sln -t:Rebuild --nologo -v m` → **0 warnings / 0 errors**.
- `dotnet test tests/Dune{Transport,Presentation,Session}.Tests/*.csproj --no-build --nologo` →
  **307 green** (150 + 75 + 82).
- Documentation check, which nothing else performs (documentation generation is off in this repo, so
  an XML comment is otherwise never parsed):
  `dotnet build DuneNetworking.sln -t:Rebuild /p:GenerateDocumentationFile=true 2>&1 | grep 'warning CS15' | grep -v CS1591`
  → expect nothing.
- `graphify update .` after any code change (the graph is currently 280 nodes / 547 edges / 8
  communities).

## Read in this order

1. `src/DuneTransport/src/Transport/Transport.cs` — the heart of the pass and the largest diff. The
   operation slot (`OpFree / OpClaimed / OpInKernel / OpParked`) is what makes a close from inside a
   completion callback possible without deadlock; continuous receive mode
   (`ReceiveContinuousAsync` / `StopContinuousReceive` / `IsContinuousReceive`) keeps a pump running on
   the frame that is already delivering, stops once on pool exhaustion with exactly one `PoolExhausted`
   report, and withdraws when a hand-armed read takes the slot. Check the close protocol against the
   comments and the comments against the code — that class of drift is what this pass kept finding.
2. `src/DuneTransport/src/Transport/Interface/ITransport.cs`, `TransportError.cs`, `TransportOptions.cs`
   — the surface the above is observable through, including the frame-length bound and the Nagle setting.
3. `src/DuneSession/src/SocketConnectors/*` — the `Try*` start/stop contracts (a synchronous state
   refusal carries no event, which is why a token spent on a refused accept is lost forever), and
   `Connection.cs`'s disconnect state machine.
4. `src/DunePresentation/src/Peer/Peer.cs`, `PeerClient.cs`, `PeerServer.cs`, `PacketError.cs`,
   `PacketRegistry.cs`, `IPacketEncryptor.cs` — `DecryptAndDeserialize`'s length bound checked before
   decryption, `Encrypt`/`Decrypt` returning `bool`, `PacketError.EncryptionFailed`, and the ownership
   rule that a segment the presentation layer refuses is released by it and reported, never both.
5. `ISegmentManager.cs` / `SerializeResult.cs` / `SegmentedBuffer.cs` — the `Segment` rename and the
   pool's single shared release callback (a closed delegate per rental would be one allocation per
   packet on the thread that must not allocate).

## Tests

Nine new files, all of them races or fuzz rather than unit asserts: `FrameFuzzTests`,
`PayloadFuzzTests`, `MalformedFrameValidationTests`, `EncryptionChurnSoakTests`,
`InlineCompletionSoakTests`, `ContinuousReceiveSoakTests`, `CloseChaosSoakTests`,
`SocketFailureClassificationTests`, `PacketSizingTests`. What to look for in each: that both sides of
the race actually ran (they assert the churn happened, not only that nothing broke), and that a wait
that times out is a failure rather than a pass — every helper here throws.

The one test this pass **deleted** was a false positive in the making: it passed with and without the
behaviour it named. Its `TransportTests.cs` doc block was also left describing a test that no longer
existed, directly above a different test's documentation; that is now a plain comment.

## Configuration

- `global.json` is **back at SDK `8.0.128`** (it had been moved to `10.0.400` earlier in this work and
  reverted on the owner's recommendation): a low pin costs nothing on a machine with a newer SDK because
  `rollForward: latestMajor` is still set, while a high pin costs every machine that has not caught up.
  Verified here, on a .NET 10 machine: `-t:Rebuild` 0 warnings, 307 tests green.
  the older pin would still build on this machine — see the decisions list in the infra plan before
  committing this one.

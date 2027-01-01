# CTEnforcer: temporary sign-in block (2026-11-30)

## Requirement

Any account can block the scheduled account (`UserB` in the example policy) temporarily from the request window, starting in x minutes and lasting y minutes. Once made, a block can't be undone, not even before it starts.

## How it works
- **Starting a block.** In the request window (CTRequest.exe), open the **Block UserB** tab (named after your own account), set "Starts in" (x) and "Lasts" (y), then confirm.
  - The window sends `TEMPBLOCK-<x>-<y>` over the request pipe; both values are in minutes.
  - Any account may send it, as with forfeits, because it only tightens.
- **The ledger.** The service records [now + x, now + x + y) in `HKLM\SOFTWARE\CTEnforcer\TempBlocks`. Each value is named after the start FILETIME and holds the end FILETIME (QWORD). Standard accounts can't write this key.
- **While a block runs.** The sign-in rule treats `BlockedUsers` (UserB) as outside every allowed window, whatever `AllowWindows` or `FrozenSchedule` say. A signed-in UserB therefore gets `FrozenAction` (shutdown).
- **No undo.**
  - There is no cancel request.
  - A block with the same start keeps the later end, so a new block only adds time.
  - Only time removes a block: expired blocks are pruned. An admin can also delete the value.
- **Limits.**
  - `TempBlock.MaxDelayMinutes`: latest start, default 1440 (1 day).
  - `TempBlock.MaxMinutes`: longest block, default 10080 (7 days).
  - At most 50 blocks can be queued at once.
- **Pause interaction.** An admin pause of the sign-in schedule or of self-set commitments suspends blocks while the pause lasts. The block's clock keeps running.
- **Failure modes.**
  - `TempBlock.Enabled=false` (or no `TempBlock` section) means blocks are ignored.
  - An unreadable ledger counts as no block, the same as forfeits.

## Tests
T8 has 28 checks:
- parsing, plus round-trip of the window's request line;
- coverage: start inclusive, end exclusive, overlapping blocks;
- the ledger: same start keeps the later end, pruning, the 50-block cap;
- no request can cancel or shorten a block, and ENDPAUSE doesn't touch blocks;
- limits, the feature switch, and the All-rules report, including while paused.

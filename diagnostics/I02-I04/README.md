# I02 and I04 buffer transfer measurement

This opt-in probe measures one `TryGetArrayBufferBytes` (I02) or one `NewArrayBuffer` (I04) call
of the VM provider: managed bytes allocated, host crossings charged and fuel charged. It is not a
timing benchmark. The retained reports compare identical sizes with identical measuring code, both
with tiered compilation disabled:

- [before](before.json), 2026-09-21: the captured-intrinsic implementation (typed-array `join` and
  decimal parsing out, `%TypedArray%.prototype.set` over per-byte value chunks in) against Broiler.VM
  `0.1.0-preview.3`, on Windows x64, .NET 10.0.12.
- [after](after.json), 2026-12-30: the profile's own `TryReadArrayBuffer` and `NewArrayBuffer` against
  the pinned Broiler.VM `0.1.0-preview.6`, on Linux x64, .NET 10.0.16.

The two were not collected on one machine, so the old implementation was measured again beside the new
one, on the second machine and pin: every host-call and fuel figure was the one retained here, and the
allocations were within 0.03% from 8,000 bytes up. The difference below is the implementation's.

Per operation, minimum of three samples, `in-step` mode (the call made inside a running step, which
is how a DOM binding reaches it). `host-turn` mode, where each call opens its own turn, shows the
same host-call and fuel figures; a construct there allocates the buffer's size once more, because its
bytes are copied for the guest's thread.

| Bytes | Read before: allocated / host calls / fuel | Read after | Construct before | Construct after |
| ---: | ---: | ---: | ---: | ---: |
| 0 | 152 / 1 / 8 | 0 / 1 / 2 | 584 / 2 / 26 | 208 / 1 / 4 |
| 1 | 576 / 3 / 33 | 32 / 1 / 3 | 1,161 / 4 / 43 | 216 / 1 / 5 |
| 64 | 1,856 / 3 / 96 | 88 / 1 / 66 | 5,778 / 4 / 232 | 272 / 1 / 68 |
| 8,000 | 130,904 / 3 / 8,032 | 8,024 / 1 / 8,002 | 602,350 / 4 / 24,040 | 8,208 / 1 / 8,004 |
| 8,001 | 131,312 / 5 / 8,057 | 8,032 / 1 / 8,003 | 602,845 / 6 / 24,057 | 8,216 / 1 / 8,005 |
| 65,536 | 1,075,928 / 19 / 65,760 | 65,560 / 1 / 65,538 | 4,953,325 / 20 / 196,760 | 65,744 / 1 / 65,540 |
| 1,048,576 | 17,145,104 / 265 / 1,051,752 | 1,048,576 / 1 / 1,048,578 | 78,956,912 / 266 / 3,147,602 | 1,048,784 / 1 / 1,048,580 |

## What each measurement includes

- **Allocated:** `GC.GetTotalAllocatedBytes(precise: true)` around the measured calls, so the
  turn's guest thread is included. Each case creates its realm, source bytes and (for reads) the
  buffer before measuring, warms one call, then records three samples; iterations shrink with size
  (64 up to 64 bytes, 16 at 8,000/8,001, 8 at 64 KiB, 1 at 1 MiB).
- **Host calls and fuel:** the difference in `VmRuntime.GetBudgetSnapshot()` consumption for
  `HostCalls` and `Fuel` across the samples, read through diagnostic-only reflection on the realm's
  runtime. A turn invocation is not a host call.
- Each read is checked for its length and last byte, and a checksum ensures every call ran.

## Reproduce

From the repository root:

```powershell
$previousTiering = $env:DOTNET_TieredCompilation
try {
    $env:DOTNET_TieredCompilation = '0'
    dotnet run --project diagnostics/I02-I04/BufferTransfer/BufferTransfer.csproj `
        -c Release-VM -- current test-results/i02-i04-buffers.json
    if ($LASTEXITCODE -ne 0) { throw 'Buffer transfer probe failed.' }
} finally {
    $env:DOTNET_TieredCompilation = $previousTiering
}
```

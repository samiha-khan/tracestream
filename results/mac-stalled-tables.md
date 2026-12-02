### Machine and settings

- CPU: unknown
- Logical cores: 8
- OS: Darwin 25.6.0 Darwin Kernel Version 25.6.0: Fri Jul 31 19:18:49 PDT 2026; root:xnu-12377.161.14~5/RELEASE_ARM64_T6000 (Arm64)
- Runtime: .NET 8.0.34 (server GC: False)
- Control period: 10 ms; sensor stream: 1000 Hz; spin threshold: 2 ms
- Per run: 1.5 s warm-up, then a 15 s measurement window; 3 repetitions per configuration
- Each client: 1 plan, 4 sensors, buffer 1000 samples, own HTTP/2 connection, reads as fast as it can unless a note says otherwise
- Run started (UTC): 2026-12-02T08:52:07.1772870Z
- Note: Stalled clients: in every run with clients, 10 of them attach a stream and never read it; the rest read as fast as they can.

Cells are `mean (min-max)` over the repetitions. **A** = coupled (lock), **A2** = the same with the lock held while handing samples to the plan, **B** = decoupled (lock-free ring).

#### Control-loop deviation from the 10 ms period: p50 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 0.35 (0.29-0.42) | 0.32 (0.29-0.38) | 0.39 (0.38-0.42) | 1.12x |

#### Control-loop deviation: p99 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 10.3 (6.08-18.5) | 9.01 (6.54-11.8) | 1660 (1270-1935) | 160.62x |

#### Control-loop deviation: p99.9 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 2467 (27.8-7127) | 905 (19.1-2663) | 6510 (4651-8714) | 2.64x |

#### Control-loop deviation: max (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 2467 (27.8-7128) | 1016 (19.6-2997) | 6510 (4652-8714) | 2.64x |

#### Time inside Publish() per iteration: p99 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 11.0 (7.12-14.8) | 8.93 (8.46-9.75) | 21.8 (12.3-35.6) | 1.98x |

#### Samples delivered per second (all clients, server-side count)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 10657 (10656-10659) | 10659 (10659-10660) | 10659 (10659-10660) | 1.00x |

#### Samples dropped per second (overflow + upstream + discarded)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 8669 (8666-8673) | 8666 (8666-8666) | 8666 (8666-8667) | 1.00x |

#### Server process CPU (cores busy)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 0.97 (0.94-1.01) | 0.93 (0.85-1.01) | 0.56 (0.53-0.60) | 0.57x |

#### GC pause time during the window (ms)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 18.3 (15.7-20.7) | 19.0 (17.1-20.6) | 22.5 (19.6-25.7) | 1.23x |

#### Client load-generator CPU (cores busy)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 1000 Hz | 0.45 (0.39-0.52) | 0.45 (0.40-0.51) | 0.42 (0.35-0.50) | 0.94x |

#### Pooled over all plan rates, by client count

Each cell pools every run with that client count (3 repetitions x number of rates). Lower is better.

| Clients | Runs per design | Metric | A mean | A median | A2 mean | A2 median | B mean | B median |
|---:|---:|---|---:|---:|---:|---:|---:|---:|
| 20 | 3 / 3 / 3 | deviation p99 (us) | 10.3 | 6.42 | 9.01 | 8.75 | 1660 | 1774 |
| 20 | 3 / 3 / 3 | deviation max (us) | 2467 | 245 | 1016 | 31.7 | 6510 | 6165 |
| 20 | 3 / 3 / 3 | time inside Publish p99 (us) | 11.0 | 11.1 | 8.93 | 8.58 | 21.8 | 17.4 |
| 20 | 3 / 3 / 3 | server CPU (cores) | 0.97 | 0.96 | 0.93 | 0.94 | 0.56 | 0.54 |

Sequence-order violations seen by clients across all runs: 0 (runs affected: 0).


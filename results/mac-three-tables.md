### Machine and settings

- CPU: unknown
- Logical cores: 8
- OS: Darwin 25.6.0 Darwin Kernel Version 25.6.0: Fri Jul 31 19:18:49 PDT 2026; root:xnu-12377.161.14~5/RELEASE_ARM64_T6000 (Arm64)
- Runtime: .NET 8.0.34 (server GC: False)
- Control period: 10 ms; sensor stream: 1000 Hz; spin threshold: 2 ms
- Per run: 1.5 s warm-up, then a 15 s measurement window; 6 repetitions per configuration
- Each client: 1 plan, 4 sensors, buffer 1000 samples, own HTTP/2 connection, reads as fast as it can unless a note says otherwise
- Run started (UTC): 2026-12-02T08:16:42.6423170Z

Cells are `mean (min-max)` over the repetitions. **A** = coupled (lock), **A2** = the same with the lock held while handing samples to the plan, **B** = decoupled (lock-free ring).

#### Control-loop deviation from the 10 ms period: p50 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 0.43 (0.33-0.54) | 0.43 (0.33-0.62) | 0.42 (0.38-0.50) | 0.97x |
| 20 | 1000 Hz | 0.39 (0.33-0.46) | 0.40 (0.33-0.46) | 0.45 (0.38-0.50) | 1.16x |

#### Control-loop deviation: p99 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 628 (6.88-950) | 847 (447-1644) | 1488 (901-2614) | 2.37x |
| 20 | 1000 Hz | 710 (8.62-1379) | 313 (73.8-676) | 1632 (1113-2554) | 2.30x |

#### Control-loop deviation: p99.9 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 5743 (1784-9337) | 5810 (3163-9580) | 5820 (1967-9969) | 1.01x |
| 20 | 1000 Hz | 6815 (1630-9993) | 5618 (1296-15210) | 6275 (3170-9977) | 0.92x |

#### Control-loop deviation: max (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 5743 (1784-9338) | 6018 (3164-10779) | 6095 (2595-10076) | 1.06x |
| 20 | 1000 Hz | 10414 (1630-24927) | 6582 (1297-20374) | 6525 (3170-10964) | 0.63x |

#### Time inside Publish() per iteration: p99 (us)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 15.2 (10.0-27.3) | 23.7 (13.8-32.4) | 23.1 (14.8-31.0) | 1.52x |
| 20 | 1000 Hz | 21.6 (13.2-36.1) | 14.7 (12.0-20.5) | 27.6 (22.8-39.8) | 1.28x |

#### Samples delivered per second (all clients, server-side count)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 2000 (1999-2001) | 2000 (1999-2001) | 2000 (1998-2001) | 1.00x |
| 20 | 1000 Hz | 19999 (19997-20002) | 19998 (19998-20000) | 20002 (19998-20011) | 1.00x |

#### Samples dropped per second (overflow + upstream + discarded)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |
| 20 | 1000 Hz | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | 0.00 (0.00-0.00) | - |

#### Server process CPU (cores busy)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 1.06 (0.99-1.26) | 1.06 (0.96-1.32) | 0.62 (0.56-0.72) | 0.58x |
| 20 | 1000 Hz | 1.14 (0.91-1.36) | 1.17 (1.08-1.31) | 0.70 (0.62-0.82) | 0.62x |

#### GC pause time during the window (ms)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 16.5 (9.52-24.8) | 18.3 (13.6-24.8) | 16.3 (14.4-18.6) | 0.99x |
| 20 | 1000 Hz | 44.0 (35.3-54.1) | 38.1 (34.8-42.0) | 43.1 (34.0-50.4) | 0.98x |

#### Client load-generator CPU (cores busy)

| Clients | Rate/plan | A: coupled | A2: coupled, lock held while offering | B: decoupled | B / A (means) |
|---:|---:|---:|---:|---:|---:|
| 20 | 100 Hz | 0.87 (0.80-1.07) | 0.88 (0.73-1.10) | 0.49 (0.40-0.59) | 0.57x |
| 20 | 1000 Hz | 0.62 (0.47-0.83) | 0.65 (0.57-0.79) | 0.56 (0.49-0.68) | 0.89x |

#### Pooled over all plan rates, by client count

Each cell pools every run with that client count (3 repetitions x number of rates). Lower is better.

| Clients | Runs per design | Metric | A mean | A median | A2 mean | A2 median | B mean | B median |
|---:|---:|---|---:|---:|---:|---:|---:|---:|
| 20 | 12 / 12 / 12 | deviation p99 (us) | 669 | 738 | 580 | 526 | 1560 | 1369 |
| 20 | 12 / 12 / 12 | deviation max (us) | 8079 | 6446 | 6300 | 4664 | 6310 | 5348 |
| 20 | 12 / 12 / 12 | time inside Publish p99 (us) | 18.4 | 16.3 | 19.2 | 16.8 | 25.4 | 24.7 |
| 20 | 12 / 12 / 12 | server CPU (cores) | 1.10 | 1.06 | 1.11 | 1.09 | 0.66 | 0.66 |

Sequence-order violations seen by clients across all runs: 0 (runs affected: 0).


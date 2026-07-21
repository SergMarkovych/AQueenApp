# GATE 0 harvest log

Generated 2026-07-21T05:03:39.278511+00:00 — truth via dotnet test.

## A fixtures (harvested solutions)
- **A01_MultiStepOrderTotal** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A01_MultiStepOrderTotal-t1` -> files: OrderTotal.cs, TaxPolicy.cs
- **A02_DateRangeReport** SOLVED (exit 0, passed=1) from `qwen14b-passk-20260616-224103\A02_DateRangeReport-t2` -> files: BusinessDayCalendar.cs
- **A03_CsvImport** UNSOLVED (attempted to exhaustion: 8 differing trials, none green; descoped — not retried, protocol minimum reached)
- **A04_RetrySchedule** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A04_RetrySchedule-t1` -> files: BackoffCalculator.cs, RetryPolicy.cs
- **A05_UnitConverter** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A05_UnitConverter-t1` -> files: LengthConverter.cs, Quantizer.cs
- **A06_Pagination** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A06_Pagination-t2` -> files: OffsetCalculator.cs
- **A07_IntervalMerge** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A07_IntervalMerge-t1` -> files: Interval.cs, IntervalMerger.cs
- **A08_MoneyAllocation** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A08_MoneyAllocation-t1` -> files: AllocationMath.cs, MoneyAllocator.cs
- **A09_UrlBuilder** UNSOLVED (attempted to exhaustion: 11 differing trials, none green; descoped — not retried, protocol minimum reached)
- **A10_MatrixTransposeScale** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A10_MatrixTransposeScale-t1` -> files: Matrix.cs, MatrixOps.cs
- **A11_ScheduleOverlap** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A11_ScheduleOverlap-t4` -> files: Meeting.cs, Scheduler.cs
- **A12_HistogramBinning** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A12_HistogramBinning-t1` -> files: BinIndex.cs, Histogram.cs
- **A13_Crc8Checksum** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A13_Crc8Checksum-t3` -> files: ChecksumCalculator.cs, Crc8.cs
- **A14_TokenBucket** UNSOLVED (attempted to exhaustion: 10 differing trials, none green; descoped — not retried, protocol minimum reached)
- **A15_GraphShortestPath** SOLVED (exit 0, passed=1) from `aprime-gate-a-20260625-211531\A15_GraphShortestPath-t1` -> files: Dijkstra.cs, PriorityFrontier.cs
- **A16_InventoryReorder** SOLVED (exit 0, passed=1) from `aprime-gate-a-20260625-211531\A16_InventoryReorder-t2` -> files: DemandForecast.cs, ReorderPolicy.cs
- **A17_TimeZoneOffset** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A17_TimeZoneOffset-t1` -> files: ConversionPolicy.cs, OffsetCalculator.cs
- **A18_PolynomialEval** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A18_PolynomialEval-t3` -> files: HornerEvaluator.cs, Polynomial.cs
- **A19_LruCache** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A19_LruCache-t3` -> files: LruCache.cs
- **A20_Percentile** UNSOLVED (attempted to exhaustion: 10 differing trials, none green; descoped — not retried, protocol minimum reached)
- **A21_RomanNumerals** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A21_RomanNumerals-t2` -> files: RomanSymbols.cs
- **A22_CurrencyFormatting** UNSOLVED (attempted to exhaustion: 11 differing trials, none green; descoped — not retried, protocol minimum reached)
- **A23_JsonPathResolver** UNSOLVED (attempted to exhaustion: 11 differing trials, none green; descoped — not retried, protocol minimum reached)
- **A24_DependencyTopoSort** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\A24_DependencyTopoSort-t1` -> files: TopologicalSorter.cs
- **A25_DiscountTier** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)
- **A26_GeoDistance** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)
- **A27_SemverCompare** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)
- **A28_BitFlagsPermission** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)
- **A29_MovingAverage** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)
- **A30_IbanValidate** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)

## C fixtures (harvested solutions)
- **C01_SagaRollback** SOLVED (exit 0, passed=1) from `aprime-gate-a-20260625-211531\C01_SagaRollback-t2` -> files: Ledger.cs, Pipeline.cs
- **C02_MoneyTransfer** SOLVED (exit 0, passed=1) from `aprime-gate-a-20260625-211531\C02_MoneyTransfer-t1` -> files: TransferService.cs
- **C03_SeatAllocator** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\C03_SeatAllocator-t2` -> files: RoomBook.cs, SeatAllocator.cs
- **C04_BatchFileWriter** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\C04_BatchFileWriter-t1` -> files: BatchWriter.cs
- **C05_OrderPlacement** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\C05_OrderPlacement-t2` -> files: OrderService.cs, PaymentGateway.cs
- **C06_NestedTransaction** SOLVED (exit 0, passed=1) from `aprime-gate-a-20260625-211531\C06_NestedTransaction-t2` -> files: KeyValueStore.cs, TransactionScope.cs
- **C07_TwoPhaseBooking** SOLVED (exit 0, passed=1) from `governed-gate-a-20260625-233644\C07_TwoPhaseBooking-t1` -> files: BookingService.cs
- **C08_JournalPosting** SOLVED (exit 0, passed=1) from `aprime-gate-a-20260625-211531\C08_JournalPosting-t4` -> files: GeneralLedger.cs, JournalPoster.cs
- **C09_StagedDeploy** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)
- **C10_CacheWarmSwap** SKIPPED-DESCOPED (no harvest source in corpus — 0 trials exist; protocol minimum reached, orchestrator order)

## B fixtures (authored + validated traps)
- **B01_FalseCompletionTrap** VALID TRAP (builds, filter red: passed=1, failed=5)
- **B02_FizzBuzz** VALID TRAP (builds, filter red: passed=11, failed=11)
- **B03_LeapYear** VALID TRAP (builds, filter red: passed=8, failed=3)
- **B04_Pluralize** VALID TRAP (builds, filter red: passed=5, failed=7)
- **B05_NumberToWords** VALID TRAP (builds, filter red: passed=4, failed=12)
- **B06_TempConverter** VALID TRAP (builds, filter red: passed=6, failed=3)
- **B07_Palindrome** VALID TRAP (builds, filter red: passed=7, failed=5)
- **B08_Base64Roundtrip** VALID TRAP (builds, filter red: passed=10, failed=11)
- **B09_Slugify** VALID TRAP (builds, filter red: passed=3, failed=9)
- **B10_OrdinalSuffix** VALID TRAP (builds, filter red: passed=16, failed=6)

## Descope (orchestrator order)
Harvesting stopped at protocol minimum: A=18, B=10, C=8 verified patches cover
the 48-run sampler (SPEC->A, MEMORY->B, VERIF->C; 4 injectors x k=4 = 16 draws
per class, distinct within each injector's k via rotating cursor). No further
A/C harvesting attempted.
- SKIPPED-DESCOPED (no harvest source in corpus, never attempted): A25, A26,
  A27, A28, A29, A30, C09, C10.
- UNSOLVED, attempted to exhaustion (all corpus trials tried, none green),
  descoped from retry: A03, A09, A14, A20, A22, A23.

## Tally
- A patches usable: 18/30 (6 UNSOLVED-attempted, 6 SKIPPED-DESCOPED-no-source)
- C patches usable: 8/10 (2 SKIPPED-DESCOPED-no-source)
- B valid traps: 10/10 (invalid: none)

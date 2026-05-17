# Batch qwen3-8b-spec-20260517-151350

- Config: `qwen3-8b-spec`
- Trials per fixture: 5
- Fixtures: SampleProject, MultiFileBug, MisleadingSymptom, RefactorRename
- API: http://localhost:5000
- Started: 2026-05-17T15:13:50.0446058-04:00

| Fixture | Pass | Median ms | Mean ms |
|---|---|---:|---:|
| MisleadingSymptom | 5/5 | 65642 | 73160 |
| MultiFileBug | 5/5 | 46702 | 44407 |
| RefactorRename | 4/5 | 48900 | 52889 |
| SampleProject | 5/5 | 27828 | 31479 |

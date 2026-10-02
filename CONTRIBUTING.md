# Contributing

SmartUpdate is a Windows-first work-in-progress. Before changing core
behavior, read `docs/current-pipeline.md` and the relevant Engine models.

- Keep compatibility decisions deterministic and inside the matching layer.
- Use reliable, documented sources; never fabricate candidates or metadata.
- Preserve the distinction between unknown, unavailable, not found, and
  actionable states.
- Add tests for behavior changes, using fakes or in-memory providers.
- Keep scanning read-only and preserve explicit authorization and validation
  gates for installation and recovery.
- Do not add arbitrary process execution, automatic reboot, bulk unattended
  installation, or AI/LLM/ML behavior.

Run the solution build and test commands from the README before submitting a
change. Keep pull requests focused and explain any change to safety boundaries.

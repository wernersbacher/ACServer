# Changelog

The ACPitwall distribution of AssettoServer has its own version numbers (`v1.0.0` onwards), independent of
upstream AssettoServer and of ACPitwall. Each version names the upstream commit it is based on.

## v1.0.0 (2026-12-08)

- First release of the ACPitwall distribution, based on upstream AssettoServer `801b122` ("update dependencies",
  2026-10-16, after `v0.0.55-pre44`)
- ACPitwall Steward bridge: race results are published with the Steward's penalties and cut decisions (bridge protocol 1)
- Race sessions and reverse-grid standings fixed
- Fatal startup errors exit with a non-zero code (78 for configuration errors, else 1)

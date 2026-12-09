# Changelog

## [Unreleased]

### Performance
- Stored-item lines are only re-formatted when their amount or the text color changes, instead of on every refresh.
- The item text color option is normalized once and reused until it changes.
- The "is this building on screen" check now computes the visible area once per frame for all buildings, instead of a camera lookup and projection per building per tick.
- Reflection lookups used to read filter selections are cached per type.
- The per-building item component cache is pruned when it grows well past the number of items currently stored, instead of only at 8192 entries.

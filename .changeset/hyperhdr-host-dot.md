---
"tizen-os-ambilight": patch
---

HyperHDR: a comma or the Arabic comma "،" that the TV keyboard types in place of the dot in the host is now read as a dot, so `192،168.50.184` connects instead of retrying forever with "Name or service not known". A host with a character that can't be in an address (a space, "/") is refused with an error that names it.

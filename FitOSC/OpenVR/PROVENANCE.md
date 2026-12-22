# OpenVR loaders

The existing loaders are unmodified Valve OpenVR v2.12.14 binaries.
Their SHA-256 hashes were compared with fresh downloads from the official tag
on 2026-10-07 and match byte-for-byte. No local native rebuild was performed.

- Windows x64: https://github.com/ValveSoftware/openvr/blob/v2.12.14/bin/win64/openvr_api.dll
- Linux x64: https://github.com/ValveSoftware/openvr/blob/v2.12.14/bin/linux64/libopenvr_api.so
- Linux ARM64: https://github.com/ValveSoftware/openvr/blob/v2.12.14/bin/linuxarm64/libopenvr_api.so
- BSD-3-Clause license: https://github.com/ValveSoftware/openvr/blob/v2.12.14/LICENSE

- `openvr_api.dll`: `e61701f75930b4c47615d17f5901ca62edf1a948f5ea804d4cbbdc94ad2e6e2e`
- `libopenvr_api.so`: `778bb97c4ccd6c99657e37c192c553d9de2eb045bff9fb2cf4bb9ac14884610d`
- `linux-arm64/libopenvr_api.so`: `7fcdc649e5371c60530080c7ed3daef978daefd97304e1ff45b312aa344b3e76`

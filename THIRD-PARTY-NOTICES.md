# Third-party notices

KSPExternalVesselHistory bundles or references the following third-party
components.

## MQTTnet

Copyright (c) 2016-2024 The contributors of MQTTnet.

Licensed under the MIT License. See https://github.com/dotnet/MQTTnet for the
full project and license text.

Bundled as `MQTTnet.dll` and `MQTTnet.Extensions.ManagedClient.dll` inside
the release zip's `GameData/KSPEVH/Plugins/` directory.

## Newtonsoft.Json

Copyright (c) 2007 James Newton-King.

Licensed under the MIT License. See https://github.com/JamesNK/Newtonsoft.Json
for the full project and license text.

Bundled as `Newtonsoft.Json.dll` inside the release zip's
`GameData/KSPEVH/Plugins/` directory. Used for serialising the polymorphic
event payload (`Dictionary<string, object>`) which Unity's built-in
`JsonUtility` cannot handle. KSP itself does not ship Newtonsoft.Json.

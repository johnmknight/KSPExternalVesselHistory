# Third-party notices

KSPExternalVesselHistory bundles or includes the following third-party
components.

## MQTTnet

Copyright (c) 2016-2024 The contributors of MQTTnet.

Licensed under the MIT License. See https://github.com/dotnet/MQTTnet for the
full project and license text.

Bundled as `MQTTnet.dll` and `MQTTnet.Extensions.ManagedClient.dll` inside
the release zip's `GameData/KSPEVH/Plugins/` directory.

## MiniJSON

Copyright (c) 2013 Calvin Rien.

Based in part on the JSON parser by Patrick van Bergen
(http://techblog.procurios.nl/k/618/news/view/14605/14863/How-do-I-write-my-own-parser-(for-JSON).html).

Licensed under the MIT License.

Embedded directly into `KSPEVH.dll` as the source file
`src/KSPEVH/History/MiniJson.cs` (MIT license header at top of the file).
Used for all JSON serialization and parsing in the plugin.

Newtonsoft.Json was the original JSON library, but Unity 2019.4's Mono
runtime (which KSP 1.12 ships) cannot resolve
`System.Runtime.Serialization v4.0.0.0` that Newtonsoft.Json's `JsonWriter`
static constructor requires. MiniJSON has zero external dependencies and
runs cleanly under Mono.

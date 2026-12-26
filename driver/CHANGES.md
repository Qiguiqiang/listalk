# Changes to Microsoft's sample

`src/SimpleAudioSample` is `audio/simpleaudiosample` of [microsoft/Windows-driver-samples](https://github.com/microsoft/Windows-driver-samples), commit `d49bb7d72f3651952b2b6e4ad28d14fe2247eb69`, under the Microsoft Public License. Two files differ from it.

**`Source/Main/SimpleAudioSample.inx`**: the names Windows shows. The sample has placeholders for them.

| String | Sample | Here |
| --- | --- | --- |
| `ProviderName`, `MfgName`, `MsCopyRight` | `TODO-Set-…` | LisTalkCam |
| `SIMPLEAUDIOSAMPLE_SA.DeviceDesc` | Virtual Audio Device (WDM) - Simple Audio Sample | LisTalkCam |
| `SimpleAudioSample.SvcDesc` | Virtual Audio Device (WDM) - Simple Audio Sample Driver | LisTalkCam virtual audio driver |
| Names of the wave and topology filters | Simple Audio Sample … | LisTalkCam … |
| `DriverVer` | 02/22/2016, 1.0.0.1 | 12/26/2026, 3.2.0.0 |

The hardware ID `ROOT\SimpleAudioSample` and the names of the service, the catalog and the `.sys` file are those of the sample.

**`Source/Filters/micarray1toptable.h`**: the category of the microphone pin is `KSNODETYPE_MICROPHONE` instead of `KSNODETYPE_MICROPHONE_ARRAY`, so Windows calls it "Microphone" rather than "Microphone Array".

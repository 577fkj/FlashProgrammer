# Third-party components

The versions below are fixed in the project and NuGet lock files. License texts are copied verbatim from the corresponding installed NuGet packages into `licenses/`, and copied alongside the application on build/publish.

| Package | Version | License / attribution |
| --- | --- | --- |
| WPF-UI | 4.3.0 | MIT; Leszek Pomianowski and WPF UI Contributors. See `licenses/WPF-UI-4.3.0-LICENSE.md`. |
| WPF-UI.Abstractions (transitive) | 4.3.0 | MIT; same upstream attribution. See `licenses/WPF-UI.Abstractions-4.3.0-LICENSE.md`. |
| WPFHexaEditor | 2.2.0 | Apache-2.0. See `licenses/WPFHexaEditor-2.2.0-LICENSE.txt`; upstream package attribution and repository revision are preserved in `licenses/WPFHexaEditor-2.2.0.nuspec`. The package does not contain a separate NOTICE file. |
| CommunityToolkit.Mvvm | 8.4.2 | MIT; .NET Foundation and Contributors. See `licenses/CommunityToolkit.Mvvm-8.4.2-LICENSE.md` and the package's complete `ThirdPartyNotices.txt`. |

The interface operation structure and programmer-backend organization were studied from AsProgrammer dregmod, commit `524ea86db4b02bcbac45eb02186e6fcfc76f85fa`, particularly `software/main.lfm`, `main.pas`, `basehw.pas` and `ch341hw.pas`. That reference project is MIT-licensed. The current WPF interface and C# adapters are independently implemented; no Pascal implementation is bundled. Repository: https://github.com/therealdreg/asprogrammer-dregmod/tree/524ea86db4b02bcbac45eb02186e6fcfc76f85fa .

`chips.json` includes normalized chip metadata from the user's local CH341A/CH347 and NeoProgrammer packages and the local Dreg flashrom v1.7.0 build (https://github.com/therealdreg/flashrom_build_windows_x64). flashrom's accompanying GPL version 2 text is preserved in `licenses/flashrom-COPYING.rst`. Importing metadata does not grant redistribution rights for the source packages. No third-party executable or database engine is included in the repository.

CH347 and CH341 vendor DLLs and drivers are not included. Installing or redistributing those binaries requires separate compliance with WCH's terms; an open-source application's license does not cover a vendor binary it uses. Native ABI declarations/diagnostics and PE checks do not establish publisher signatures or grant redistribution rights. Vendor CH341PAR download reference: https://www.wch.cn/downloads/CH341PAR_ZIP.html .

`Assets/Neo/` contains toolbar and socket-placement PNG images extracted from the user's local NeoProgrammer 2.2.0.10 executable. `tools/chip-import/NeoProgrammer.StatBits.xml`, `NeoProgrammer.FuseBits.xml` and `NeoProgrammer.ChipList.xml` preserve its register descriptions, AVR fuse definitions and chip parameters. These resources retain their original authors' rights. Their inclusion for this project does not grant redistribution rights to NeoProgrammer assets.

The application currently relies on an installed .NET Windows Desktop runtime. A future self-contained installer must also preserve the runtime's own third-party notices. This inventory does not declare a license for FlashProgrammer itself or constitute legal review of a release.

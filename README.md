# SolutionFlow

![SolutionFlow icon](SolutionFlow/Resources/Icon.png)

*Orchestrate your Visual Studio project launches.*

SolutionFlow starts, debugs, and stops multiple projects from one toolbar in Visual Studio. Save the projects, launch order, and delays for each workflow as a startup profile.

- Run an entire startup sequence or control one project at a time.
- Switch profiles from the Visual Studio toolbar, or import Visual Studio startup profiles.
- Choose whether each project runs with the debugger and which `launchSettings.json` profile it uses.
- Jump to the window or terminal of a running project.

## Get started

Install the SolutionFlow VSIX in 64-bit Visual Studio 2022 or 2026. Open a solution and choose **View > Other Windows > SolutionFlow**. Configure your projects, save a startup profile, and select it from the SolutionFlow toolbar to start the sequence.

Named profiles are stored in `solutionflow.json` next to the solution. When that file is absent, SolutionFlow can read profiles from earlier builds in `launchbaton.json` or `solutionrunner.json`. Changes are saved to `solutionflow.json`.

## Build

Open `SolutionFlow.sln` in Visual Studio with the **Visual Studio extension development** workload and build the **Release** configuration. The versioned VSIX is copied to `artifacts/`.

## Credits and license

SolutionFlow is a standalone fork of [SolutionRunner](https://github.com/YehudaKremer/SolutionRunner), originally created by **Yehuda Kremer**. Thanks to Yehuda for the original extension and the foundation for this fork.

The VSIX includes the full license text and the original copyright notice. [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0)

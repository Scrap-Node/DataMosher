# Third-party notices

DataMosher is licensed under the Apache License, Version 2.0: see `LICENSE`
and `NOTICE`. The desktop application ships with the third-party components
below, each under its own license.

`LICENSE`, `NOTICE`, this file and the `licenses/` folder are installed with
the application: in `DataMosher.app/Contents/MacOS/` on macOS, next to
`DataMosher.exe` on Windows.

## FFmpeg

https://ffmpeg.org

The `ffmpeg-bin/` folder contains the `ffmpeg` and `ffprobe` programs from
FFmpeg, licensed under the GNU Lesser General Public License, version 2.1 or
later. They are built from the unmodified FFmpeg sources, without any
external library, by `tools/ffmpeg/fetch-ffmpeg.sh` in
https://github.com/Scrap-Node/DataMosher. DataMosher runs them as separate
programs and does not link to them: you may replace them with your own build
of FFmpeg.

`ffmpeg-bin/` also holds their license (`COPYING.LGPLv2.1`, `LICENSE.md`)
and `SOURCES.txt`, which gives the exact version, where to get the
corresponding source code and how they were built. The source archive is
published with each DataMosher release:
https://github.com/Scrap-Node/DataMosher/releases

## .NET runtime and ASP.NET Core

The application includes the .NET runtime and ASP.NET Core.

Copyright (c) .NET Foundation and Contributors. MIT License.

The license and the notices of the components they include are copied from
the runtime packages at build time: `licenses/dotnet/LICENSE.TXT`,
`licenses/dotnet/THIRD-PARTY-NOTICES.TXT` and
`licenses/aspnetcore/THIRD-PARTY-NOTICES.TXT`.

## Photino.NET and Photino.Native

https://github.com/tryphotino/photino.NET and
https://github.com/tryphotino/photino.Native

Copyright (C) TryPhotino. Licensed under the Apache License, Version 2.0, the
same license as DataMosher: see `LICENSE`.

On Windows, Photino.Native includes the three components below.

### Microsoft WebView2 SDK (WebView2Loader.dll)

```
Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its contributors 
may not be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### Windows Implementation Library (WIL)

https://github.com/microsoft/wil

```
MIT License

Copyright (c) Microsoft Corporation. All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE
```

### WinToast

https://github.com/mohabouje/WinToast

```
Copyright (C) 2016-2019 Mohammed Boujemaoui <mohabouje@gmail.com>

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## Web interface: Angular, RxJS, ScrapUI

The licenses of the packages bundled into the interface (Angular, RxJS,
tslib, ScrapUI) are listed in `wwwroot/3rdpartylicenses.txt`, generated by
the Angular build.

## DataGlitchCore

https://github.com/Scrap-Node/DataGlitchCore

Licensed under the Apache License, Version 2.0, the same license as
DataMosher: see `LICENSE`. Its `NOTICE` file reads:

```
DataGlitchCore
Copyright 2026 Côme Chaslerie

Licensed under the Apache License, Version 2.0. See the LICENSE file.

The license covers the code. It does not cover the "Scrap" and "ScrapNode"
names, the ScrapNode logos (including any logo or icon files in this
repository) or any other trademark or distinctive sign of ScrapNode
projects: all rights to them are reserved (see also section 6 of the
license). Forks and derivative works are welcome under their own name.
```

# Third-party notices

## Microsoft Windows-driver-samples: hid/vhidmini2

The UMDF 2 HID minidriver in `driver/` is adapted from the `hid/vhidmini2`
sample in Microsoft's `Windows-driver-samples` repository.

```text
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
SOFTWARE.
```

## G920 report descriptor reference

The 168-byte G920 HID report descriptor used by the virtual device was checked
against `G920HidDescriptor.Bytes` from
[`camborambo/SteeringWheelEmulator`](https://github.com/camborambo/SteeringWheelEmulator).
Only the descriptor bytes were used as a compatibility reference; no code from
that project is included here.

## Logitech G920 identity

Logitech, G920 and Driving Force are trademarks or registered trademarks of
Logitech. This project is not affiliated with, endorsed by or licensed by
Logitech. It presents a virtual HID device with the G920 identifiers, product
strings and report descriptor so that games with built-in G920 support can
recognize it. Use it for personal/educational DIY purposes only; do not sell it
or represent it as a Logitech product.

## Other dependencies

The Windows client uses .NET 10 and the `System.IO.Ports` NuGet package
(MIT licensed, Copyright (c) .NET Foundation and Contributors). The driver
build uses Microsoft's Windows 11 SDK and WDK; those tools are not included in
this repository.

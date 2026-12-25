/*++

Copyright (C) Microsoft Corporation, All Rights Reserved.

Module Name:

    vhidmini.cpp

Abstract:

    This module contains the implementation of the driver

Environment:

    Windows Driver Framework (WDF)

--*/

#include "VirtualWheel.h"

//
// The manual-queue timer runs every 10 ms (in practice the system timer
// granularity is about 15.6 ms). When the wheel state has not changed, a
// keep-alive input report is still produced every 16 ticks (~250 ms) so games
// see a live device even while the wheel is stationary or the client is not
// running.
//
#define WHEEL_KEEPALIVE_TIMER_TICKS  16

//
// Authentic Logitech G920 (046D:C262) HID report descriptor (168 bytes),
// copied from a real G920. Windows/DirectInput therefore enumerate this
// device as a real G920 with no Logitech driver required. No force feedback
// (PID) usages are present, matching the real wheel's vendor HID++ style
// report layout.
//
// Collection 1 (Report ID 0x01, 9-byte payload):
//   hat (4 bits) + 19 buttons + 1 pad, X 16-bit, Y/Z/Rz 8-bit pedals,
//   3 vendor bits + 5 pad.
// Collection 2 (Report ID 0x11, 19-byte input/output vendor report).
// Collection 3 (Report ID 0x12, 63-byte input/output vendor report).
//
HID_REPORT_DESCRIPTOR       G_DefaultReportDescriptor[] = {
    0x05, 0x01,             // USAGE_PAGE (Generic Desktop)
    0x09, 0x04,             // USAGE (Joystick)
    0xA1, 0x01,             // COLLECTION (Application)
    0xA1, 0x02,             //   COLLECTION (Logical/Physical)
    0x85, 0x01,             //     REPORT_ID (1)
    0x15, 0x00,             //     LOGICAL_MINIMUM (0)
    0x25, 0x07,             //     LOGICAL_MAXIMUM (7)
    0x35, 0x00,             //     PHYSICAL_MINIMUM (0)
    0x46, 0x3B, 0x01,       //     PHYSICAL_MAXIMUM (315)
    0x65, 0x14,             //     UNIT (Degrees)
    0x09, 0x39,             //     USAGE (Hat switch)
    0x75, 0x04,             //     REPORT_SIZE (4)
    0x95, 0x01,             //     REPORT_COUNT (1)
    0x81, 0x42,             //     INPUT (Data,Var,Abs,Null)
    0x65, 0x00,             //     UNIT (None)
    0x25, 0x01,             //     LOGICAL_MAXIMUM (1)
    0x45, 0x01,             //     PHYSICAL_MAXIMUM (1)
    0x05, 0x09,             //     USAGE_PAGE (Button)
    0x19, 0x01,             //     USAGE_MINIMUM (Button 1)
    0x29, 0x13,             //     USAGE_MAXIMUM (Button 19)
    0x75, 0x01,             //     REPORT_SIZE (1)
    0x95, 0x13,             //     REPORT_COUNT (19)
    0x81, 0x02,             //     INPUT (Data,Var,Abs)
    0x95, 0x01,             //     REPORT_COUNT (1)
    0x81, 0x01,             //     INPUT (Const,Array,Abs) - 1 pad bit
    0x27, 0xFF, 0xFF, 0x00, 0x00, // LOGICAL_MAXIMUM (65535)
    0x47, 0xFF, 0xFF, 0x00, 0x00, // PHYSICAL_MAXIMUM (65535)
    0x05, 0x01,             //     USAGE_PAGE (Generic Desktop)
    0x09, 0x30,             //     USAGE (X) steering
    0x75, 0x10,             //     REPORT_SIZE (16)
    0x95, 0x01,             //     REPORT_COUNT (1)
    0x81, 0x02,             //     INPUT (Data,Var,Abs)
    0x26, 0xFF, 0x00,       //     LOGICAL_MAXIMUM (255)
    0x46, 0xFF, 0x00,       //     PHYSICAL_MAXIMUM (255)
    0x09, 0x31,             //     USAGE (Y) accelerator
    0x09, 0x32,             //     USAGE (Z) brake
    0x09, 0x35,             //     USAGE (Rz) clutch
    0x75, 0x08,             //     REPORT_SIZE (8)
    0x95, 0x03,             //     REPORT_COUNT (3)
    0x81, 0x02,             //     INPUT (Data,Var,Abs)
    0x25, 0x01,             //     LOGICAL_MAXIMUM (1)
    0x45, 0x01,             //     PHYSICAL_MAXIMUM (1)
    0x06, 0x09, 0xFF,       //     USAGE_PAGE (Vendor 0xFF09)
    0x19, 0x01,             //     USAGE_MINIMUM (1)
    0x29, 0x03,             //     USAGE_MAXIMUM (3)
    0x75, 0x01,             //     REPORT_SIZE (1)
    0x95, 0x03,             //     REPORT_COUNT (3)
    0x81, 0x02,             //     INPUT (Data,Var,Abs)
    0x95, 0x05,             //     REPORT_COUNT (5)
    0x81, 0x01,             //     INPUT (Const,Array,Abs) - 5 pad bits
    0xC0,                   //   END_COLLECTION
    0xC0,                   // END_COLLECTION

    // Vendor collection: Report ID 0x11, 19-byte input/output
    0x06, 0x43, 0xFF,       // USAGE_PAGE (Vendor 0xFF43)
    0x0A, 0x02, 0x06,       // USAGE (Vendor 0x0602)
    0xA1, 0x01,             // COLLECTION (Application)
    0x85, 0x11,             //   REPORT_ID (0x11)
    0x75, 0x08,             //   REPORT_SIZE (8)
    0x95, 0x13,             //   REPORT_COUNT (19)
    0x15, 0x00,             //   LOGICAL_MINIMUM (0)
    0x26, 0xFF, 0x00,       //   LOGICAL_MAXIMUM (255)
    0x09, 0x02,             //   USAGE (2)
    0x81, 0x00,             //   INPUT (Data,Array,Abs)
    0x09, 0x02,             //   USAGE (2)
    0x91, 0x00,             //   OUTPUT (Data,Array,Abs)
    0xC0,                   // END_COLLECTION

    // Vendor collection: Report ID 0x12, 63-byte input/output
    0x06, 0x43, 0xFF,       // USAGE_PAGE (Vendor 0xFF43)
    0x0A, 0x04, 0x06,       // USAGE (Vendor 0x0604)
    0xA1, 0x01,             // COLLECTION (Application)
    0x85, 0x12,             //   REPORT_ID (0x12)
    0x75, 0x08,             //   REPORT_SIZE (8)
    0x95, 0x3F,             //   REPORT_COUNT (63)
    0x15, 0x00,             //   LOGICAL_MINIMUM (0)
    0x26, 0xFF, 0x00,       //   LOGICAL_MAXIMUM (255)
    0x09, 0x04,             //   USAGE (4)
    0x81, 0x00,             //   INPUT (Data,Array,Abs)
    0x09, 0x04,             //   USAGE (4)
    0x91, 0x00,             //   OUTPUT (Data,Array,Abs)
    0xC0                    // END_COLLECTION
};

//
// This is the default HID descriptor returned by the mini driver
// in response to IOCTL_HID_GET_DEVICE_DESCRIPTOR. The size
// of report descriptor is currently the size of G_DefaultReportDescriptor.
//

HID_DESCRIPTOR              G_DefaultHidDescriptor = {
    0x09,   // length of HID descriptor
    0x21,   // descriptor type == HID  0x21
    0x0100, // hid spec release
    0x00,   // country code == Not Specified
    0x01,   // number of HID class descriptors
    {                                       //DescriptorList[0]
        0x22,                               //report descriptor type 0x22
        sizeof(G_DefaultReportDescriptor)   //total length of report descriptor
    }
};

NTSTATUS
DriverEntry(
    _In_  PDRIVER_OBJECT    DriverObject,
    _In_  PUNICODE_STRING   RegistryPath
    )
/*++

Routine Description:
    DriverEntry initializes the driver and is the first routine called by the
    system after the driver is loaded. DriverEntry specifies the other entry
    points in the function driver, such as EvtDevice and DriverUnload.

Parameters Description:

    DriverObject - represents the instance of the function driver that is loaded
    into memory. DriverEntry must initialize members of DriverObject before it
    returns to the caller. DriverObject is allocated by the system before the
    driver is loaded, and it is released by the system after the system unloads
    the function driver from memory.

    RegistryPath - represents the driver specific path in the Registry.
    The function driver can use the path to store driver related data between
    reboots. The path does not store hardware instance specific data.

Return Value:

    STATUS_SUCCESS, or another status value for which NT_SUCCESS(status) equals
                    TRUE if successful,

    STATUS_UNSUCCESSFUL, or another status for which NT_SUCCESS(status) equals
                    FALSE otherwise.

--*/
{
    WDF_DRIVER_CONFIG       config;
    NTSTATUS                status;

    KdPrint(("DriverEntry for VirtualWheel\n"));

#ifdef _KERNEL_MODE
    //
    // Opt-in to using non-executable pool memory on Windows 8 and later.
    // https://msdn.microsoft.com/en-us/library/windows/hardware/hh920402(v=vs.85).aspx
    //
    ExInitializeDriverRuntime(DrvRtPoolNxOptIn);
#endif

    WDF_DRIVER_CONFIG_INIT(&config, EvtDeviceAdd);

    status = WdfDriverCreate(DriverObject,
                            RegistryPath,
                            WDF_NO_OBJECT_ATTRIBUTES,
                            &config,
                            WDF_NO_HANDLE);
    if (!NT_SUCCESS(status)) {
        KdPrint(("Error: WdfDriverCreate failed 0x%x\n", status));
        return status;
    }

    return status;
}

NTSTATUS
EvtDeviceAdd(
    _In_  WDFDRIVER         Driver,
    _Inout_ PWDFDEVICE_INIT DeviceInit
    )
/*++
Routine Description:

    EvtDeviceAdd is called by the framework in response to AddDevice
    call from the PnP manager. We create and initialize a device object to
    represent a new instance of the device.

Arguments:

    Driver - Handle to a framework driver object created in DriverEntry

    DeviceInit - Pointer to a framework-allocated WDFDEVICE_INIT structure.

Return Value:

    NTSTATUS

--*/
{
    NTSTATUS                status;
    WDF_OBJECT_ATTRIBUTES   deviceAttributes;
    WDFDEVICE               device;
    PDEVICE_CONTEXT         deviceContext;
    PHID_DEVICE_ATTRIBUTES  hidAttributes;
    UNREFERENCED_PARAMETER  (Driver);

    KdPrint(("Enter EvtDeviceAdd\n"));

    //
    // Mark ourselves as a filter, which also relinquishes power policy ownership
    //
    WdfFdoInitSetFilter(DeviceInit);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
                            &deviceAttributes,
                            DEVICE_CONTEXT);

    status = WdfDeviceCreate(&DeviceInit,
                            &deviceAttributes,
                            &device);
    if (!NT_SUCCESS(status)) {
        KdPrint(("Error: WdfDeviceCreate failed 0x%x\n", status));
        return status;
    }

    deviceContext = GetDeviceContext(device);
    deviceContext->Device       = device;

    //
    // Neutral G920 state: centred steering, pedals released (raw 0xFF),
    // no buttons, hat null. The client overwrites the state as soon as it
    // pushes a valid control report.
    //
    RtlZeroMemory(&deviceContext->InputReport, sizeof(deviceContext->InputReport));
    deviceContext->InputReport.ReportId = WHEEL_INPUT_REPORT_ID;
    deviceContext->InputReport.State.HatButtons[0] = WHEEL_HAT_NULL;
    deviceContext->InputReport.State.Steering = WHEEL_STEERING_CENTRE;
    deviceContext->InputReport.State.Throttle = WHEEL_PEDAL_RELEASED;
    deviceContext->InputReport.State.Brake = WHEEL_PEDAL_RELEASED;
    deviceContext->InputReport.State.Clutch = WHEEL_PEDAL_RELEASED;
    deviceContext->InputReport.State.Vendor = WHEEL_VENDOR_FLAGS;
    RtlZeroMemory(&deviceContext->LastSubmittedReport, sizeof(deviceContext->LastSubmittedReport));
    deviceContext->HasSubmittedState = FALSE;
    deviceContext->TimerTicksSinceSubmit = 0;

    hidAttributes = &deviceContext->HidDeviceAttributes;
    RtlZeroMemory(hidAttributes, sizeof(HID_DEVICE_ATTRIBUTES));
    hidAttributes->Size         = sizeof(HID_DEVICE_ATTRIBUTES);
    hidAttributes->VendorID     = HIDMINI_VID;
    hidAttributes->ProductID    = HIDMINI_PID;
    hidAttributes->VersionNumber = HIDMINI_VERSION;

    status = QueueCreate(device,
                         &deviceContext->DefaultQueue);
    if( !NT_SUCCESS(status) ) {
        return status;
    }

    status = ManualQueueCreate(device,
                               &deviceContext->ManualQueue);
    if( !NT_SUCCESS(status) ) {
        return status;
    }

    //
    // Use default "HID Descriptor" (hardcoded). We will set the
    // wReportLength memeber of HID descriptor when we read the
    // the report descriptor either from registry or the hard-coded
    // one.
    //
    deviceContext->HidDescriptor = G_DefaultHidDescriptor;

    //
    // Check to see if we need to read the Report Descriptor from
    // registry. If the "ReadFromRegistry" flag in the registry is set
    // then we will read the descriptor from registry using routine
    // ReadDescriptorFromRegistry(). Otherwise, we will use the
    // hard-coded default report descriptor.
    //

    status = CheckRegistryForDescriptor(device);
    if (NT_SUCCESS(status)){
        //
        // We need to read read descriptor from registry
        //
        status = ReadDescriptorFromRegistry(device);
        if (!NT_SUCCESS(status)){
            KdPrint(("Failed to read descriptor from registry\n"));
        }
    }

    //
    // We will use hard-coded report descriptor if registry one is not used.
    //
    if (!NT_SUCCESS(status)){
        deviceContext->ReportDescriptor = G_DefaultReportDescriptor;
        KdPrint(("Using Hard-coded Report descriptor\n"));
        status = STATUS_SUCCESS;
    }

    return status;
}

#ifdef _KERNEL_MODE
EVT_WDF_IO_QUEUE_IO_INTERNAL_DEVICE_CONTROL EvtIoDeviceControl;
#else
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL          EvtIoDeviceControl;
#endif

NTSTATUS
QueueCreate(
    _In_  WDFDEVICE         Device,
    _Out_ WDFQUEUE          *Queue
    )
/*++
Routine Description:

    This function creates a default, parallel I/O queue to proces IOCTLs
    from hidclass.sys.

Arguments:

    Device - Handle to a framework device object.

    Queue - Output pointer to a framework I/O queue handle, on success.

Return Value:

    NTSTATUS

--*/
{
    NTSTATUS                status;
    WDF_IO_QUEUE_CONFIG     queueConfig;
    WDF_OBJECT_ATTRIBUTES   queueAttributes;
    WDFQUEUE                queue;
    PQUEUE_CONTEXT          queueContext;

    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(
                            &queueConfig,
                            WdfIoQueueDispatchParallel);

#ifdef _KERNEL_MODE
    queueConfig.EvtIoInternalDeviceControl  = EvtIoDeviceControl;
#else
    //
    // HIDclass uses INTERNAL_IOCTL which is not supported by UMDF. Therefore
    // the hidumdf.sys changes the IOCTL type to DEVICE_CONTROL for next stack
    // and sends it down
    //
    queueConfig.EvtIoDeviceControl          = EvtIoDeviceControl;
#endif

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
                            &queueAttributes,
                            QUEUE_CONTEXT);

    status = WdfIoQueueCreate(
                            Device,
                            &queueConfig,
                            &queueAttributes,
                            &queue);

    if( !NT_SUCCESS(status) ) {
        KdPrint(("WdfIoQueueCreate failed 0x%x\n",status));
        return status;
    }

    queueContext = GetQueueContext(queue);
    queueContext->Queue         = queue;
    queueContext->DeviceContext = GetDeviceContext(Device);

    *Queue = queue;
    return status;
}

VOID
EvtIoDeviceControl(
    _In_  WDFQUEUE          Queue,
    _In_  WDFREQUEST        Request,
    _In_  size_t            OutputBufferLength,
    _In_  size_t            InputBufferLength,
    _In_  ULONG             IoControlCode
    )
/*++
Routine Description:

    This event callback function is called when the driver receives an

    (KMDF) IOCTL_HID_Xxx code when handlng IRP_MJ_INTERNAL_DEVICE_CONTROL
    (UMDF) IOCTL_HID_Xxx, IOCTL_UMDF_HID_Xxx when handling IRP_MJ_DEVICE_CONTROL

Arguments:

    Queue - A handle to the queue object that is associated with the I/O request

    Request - A handle to a framework request object.

    OutputBufferLength - The length, in bytes, of the request's output buffer,
            if an output buffer is available.

    InputBufferLength - The length, in bytes, of the request's input buffer, if
            an input buffer is available.

    IoControlCode - The driver or system defined IOCTL associated with the request

Return Value:

    NTSTATUS

--*/
{
    NTSTATUS                status;
    BOOLEAN                 completeRequest = TRUE;
    WDFDEVICE               device = WdfIoQueueGetDevice(Queue);
    PDEVICE_CONTEXT         deviceContext = NULL;
    PQUEUE_CONTEXT          queueContext = GetQueueContext(Queue);
    UNREFERENCED_PARAMETER  (OutputBufferLength);
    UNREFERENCED_PARAMETER  (InputBufferLength);

    deviceContext = GetDeviceContext(device);

    switch (IoControlCode)
    {
    case IOCTL_HID_GET_DEVICE_DESCRIPTOR:   // METHOD_NEITHER
        //
        // Retrieves the device's HID descriptor.
        //
        _Analysis_assume_(deviceContext->HidDescriptor.bLength != 0);
        status = RequestCopyFromBuffer(Request,
                            &deviceContext->HidDescriptor,
                            deviceContext->HidDescriptor.bLength);
        break;

    case IOCTL_HID_GET_DEVICE_ATTRIBUTES:   // METHOD_NEITHER
        //
        //Retrieves a device's attributes in a HID_DEVICE_ATTRIBUTES structure.
        //
        status = RequestCopyFromBuffer(Request,
                            &queueContext->DeviceContext->HidDeviceAttributes,
                            sizeof(HID_DEVICE_ATTRIBUTES));
        break;

    case IOCTL_HID_GET_REPORT_DESCRIPTOR:   // METHOD_NEITHER
        //
        //Obtains the report descriptor for the HID device.
        //
        status = RequestCopyFromBuffer(Request,
                            deviceContext->ReportDescriptor,
                            deviceContext->HidDescriptor.DescriptorList[0].wReportLength);
        break;

    case IOCTL_HID_READ_REPORT:             // METHOD_NEITHER
        //
        // Returns a report from the device into a class driver-supplied
        // buffer.
        //
        status = ReadReport(queueContext, Request, &completeRequest);
        break;

    case IOCTL_HID_WRITE_REPORT:            // METHOD_NEITHER
        //
        // Transmits a class driver-supplied report to the device.
        //
        status = WriteReport(queueContext, Request);
        break;

#ifdef _KERNEL_MODE

    case IOCTL_HID_GET_FEATURE:             // METHOD_OUT_DIRECT

        status = GetFeature(queueContext, Request);
        break;

    case IOCTL_HID_SET_FEATURE:             // METHOD_IN_DIRECT

        status = SetFeature(queueContext, Request);
        break;

    case IOCTL_HID_GET_INPUT_REPORT:        // METHOD_OUT_DIRECT

        status = GetInputReport(queueContext, Request);
        break;

    case IOCTL_HID_SET_OUTPUT_REPORT:       // METHOD_IN_DIRECT

        status = SetOutputReport(queueContext, Request);
        break;

#else // UMDF specific

    //
    // HID minidriver IOCTL uses HID_XFER_PACKET which contains an embedded pointer.
    //
    //   typedef struct _HID_XFER_PACKET {
    //     PUCHAR reportBuffer;
    //     ULONG  reportBufferLen;
    //     UCHAR  reportId;
    //   } HID_XFER_PACKET, *PHID_XFER_PACKET;
    //
    // UMDF cannot handle embedded pointers when marshalling buffers between processes.
    // Therefore a special driver mshidumdf.sys is introduced to convert such IRPs to
    // new IRPs (with new IOCTL name like IOCTL_UMDF_HID_Xxxx) where:
    //
    //   reportBuffer - passed as one buffer inside the IRP
    //   reportId     - passed as a second buffer inside the IRP
    //
    // The new IRP is then passed to UMDF host and driver for further processing.
    //

    case IOCTL_UMDF_HID_GET_FEATURE:        // METHOD_NEITHER

        status = GetFeature(queueContext, Request);
        break;

    case IOCTL_UMDF_HID_SET_FEATURE:        // METHOD_NEITHER

        status = SetFeature(queueContext, Request);
        break;

    case IOCTL_UMDF_HID_GET_INPUT_REPORT:  // METHOD_NEITHER

        status = GetInputReport(queueContext, Request);
        break;

    case IOCTL_UMDF_HID_SET_OUTPUT_REPORT: // METHOD_NEITHER

        status = SetOutputReport(queueContext, Request);
        break;

#endif // _KERNEL_MODE

    case IOCTL_HID_GET_STRING:                      // METHOD_NEITHER

        status = GetString(Request);
        break;

    case IOCTL_HID_GET_INDEXED_STRING:              // METHOD_OUT_DIRECT

        status = GetIndexedString(Request);
        break;

    case IOCTL_HID_SEND_IDLE_NOTIFICATION_REQUEST:  // METHOD_NEITHER
        //
        // This has the USBSS Idle notification callback. If the lower driver
        // can handle it (e.g. USB stack can handle it) then pass it down
        // otherwise complete it here as not inplemented. For a virtual
        // device, idling is not needed.
        //
        // Not implemented. fall through...
        //
    case IOCTL_HID_ACTIVATE_DEVICE:                 // METHOD_NEITHER
    case IOCTL_HID_DEACTIVATE_DEVICE:               // METHOD_NEITHER
    case IOCTL_GET_PHYSICAL_DESCRIPTOR:             // METHOD_OUT_DIRECT
        //
        // We don't do anything for these IOCTLs but some minidrivers might.
        //
        // Not implemented. fall through...
        //
    default:
        status = STATUS_NOT_IMPLEMENTED;
        break;
    }

    //
    // Complete the request. Information value has already been set by request
    // handlers.
    //
    if (completeRequest) {
        WdfRequestComplete(Request, status);
    }
}

NTSTATUS
RequestCopyFromBuffer(
    _In_  WDFREQUEST        Request,
    _In_  PVOID             SourceBuffer,
    _When_(NumBytesToCopyFrom == 0, __drv_reportError(NumBytesToCopyFrom cannot be zero))
    _In_  size_t            NumBytesToCopyFrom
    )
/*++

Routine Description:

    A helper function to copy specified bytes to the request's output memory

Arguments:

    Request - A handle to a framework request object.

    SourceBuffer - The buffer to copy data from.

    NumBytesToCopyFrom - The length, in bytes, of data to be copied.

Return Value:

    NTSTATUS

--*/
{
    NTSTATUS                status;
    WDFMEMORY               memory;
    size_t                  outputBufferLength;

    status = WdfRequestRetrieveOutputMemory(Request, &memory);
    if( !NT_SUCCESS(status) ) {
        KdPrint(("WdfRequestRetrieveOutputMemory failed 0x%x\n",status));
        return status;
    }

    WdfMemoryGetBuffer(memory, &outputBufferLength);
    if (outputBufferLength < NumBytesToCopyFrom) {
        status = STATUS_INVALID_BUFFER_SIZE;
        KdPrint(("RequestCopyFromBuffer: buffer too small. Size %d, expect %d\n",
                (int)outputBufferLength, (int)NumBytesToCopyFrom));
        return status;
    }

    status = WdfMemoryCopyFromBuffer(memory,
                                    0,
                                    SourceBuffer,
                                    NumBytesToCopyFrom);
    if( !NT_SUCCESS(status) ) {
        KdPrint(("WdfMemoryCopyFromBuffer failed 0x%x\n",status));
        return status;
    }

    WdfRequestSetInformation(Request, NumBytesToCopyFrom);
    return status;
}

//
// Complete ONE pending IOCTL_HID_READ_REPORT with the current wheel state.
//
// Called from three places:
//   * WriteReport() / SetOutputReport() - Force = FALSE, so a report is
//     produced only when the state actually changed (or nothing was sent
//     yet). This delivers steering changes with minimal latency.
//   * EvtTimerFunc() - Force = FALSE normally, and Force = TRUE once every
//     WHEEL_KEEPALIVE_TIMER_TICKS so a game that opens the device still
//     receives reports while the wheel is stationary or the client is not
//     running.
//
// Only one read request is completed per call on purpose. HIDClass keeps
// several read requests outstanding (8 have been observed); completing all of
// them with the same state enqueues that many duplicate input reports in
// HIDClass's per-handle queue. A game polling slower than those duplicates
// arrive then falls behind and steering appears delayed by hundreds of
// milliseconds. One report per state change (plus the keep-alive) keeps the
// queue short and steering latency at a few milliseconds.
//
VOID
SubmitWheelState(
    _In_ PDEVICE_CONTEXT DeviceContext,
    _In_ BOOLEAN         Force
    )
{
    WDFQUEUE   queue = DeviceContext->ManualQueue;
    WDFREQUEST request = NULL;
    NTSTATUS   status;

    if (!Force &&
        DeviceContext->HasSubmittedState &&
        RtlEqualMemory(&DeviceContext->InputReport,
                       &DeviceContext->LastSubmittedReport,
                       sizeof(WHEEL_INPUT_REPORT))) {
        return;
    }

    status = WdfIoQueueRetrieveNextRequest(queue, &request);
    if (!NT_SUCCESS(status)) {
        // No reader has a request parked right now. LastSubmittedReport is not
        // updated, so the next request (or timer tick) still sees the change.
        return;
    }

    status = RequestCopyFromBuffer(
                    request,
                    &DeviceContext->InputReport,
                    sizeof(WHEEL_INPUT_REPORT));

    WdfRequestComplete(request, status);

    if (NT_SUCCESS(status)) {
        DeviceContext->LastSubmittedReport = DeviceContext->InputReport;
        DeviceContext->HasSubmittedState = TRUE;
        DeviceContext->TimerTicksSinceSubmit = 0;
    }
}

NTSTATUS
ReadReport(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request,
    _Always_(_Out_)
          BOOLEAN*          CompleteRequest
    )
/*++

Routine Description:

    Handles IOCTL_HID_READ_REPORT for the HID collection. Normally the request
    will be forwarded to a manual queue for further process. In that case, the
    caller should not try to complete the request at this time, as the request
    will later be retrieved back from the manually queue and completed there.
    However, if for some reason the forwarding fails, the caller still need
    to complete the request with proper error code immediately.

Arguments:

    QueueContext - The object context associated with the queue

    Request - Pointer to  Request Packet.

    CompleteRequest - A boolean output value, indicating whether the caller
            should complete the request or not

Return Value:

    NT status code.

--*/
{
    NTSTATUS                status;

    KdPrint(("ReadReport\n"));

    //
    // forward the request to manual queue
    //
    status = WdfRequestForwardToIoQueue(
                            Request,
                            QueueContext->DeviceContext->ManualQueue);
    if( !NT_SUCCESS(status) ) {
        KdPrint(("WdfRequestForwardToIoQueue failed with 0x%x\n", status));
        *CompleteRequest = TRUE;
    }
    else {
        *CompleteRequest = FALSE;
    }

    return status;
}

//
// Handles an output report from the HID client.
//
//   Report ID 0x11 (20 bytes): vendor HID++ style report. If it carries the
//     client control magic/version and looks like a G920 wheel state, copy
//     the 9-byte state into InputReport and push it immediately. Other 0x11
//     payloads are accepted and ignored.
//   Report ID 0x12 (64 bytes): long vendor report, accepted and ignored.
//
// The report buffer passed by HIDClass starts with the Report ID byte.
//
static NTSTATUS
HandleOutputReport(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
{
    NTSTATUS                status;
    HID_XFER_PACKET         packet;
    ULONG                   expectedSize;
    BOOLEAN                 stateUpdated = FALSE;

    status = RequestGetHidXferPacket_ToWriteToDevice(
                            Request,
                            &packet);
    if( !NT_SUCCESS(status) ) {
        return status;
    }

    if (packet.reportId == WHEEL_OUTPUT_REPORT_ID) {
        expectedSize = WHEEL_OUTPUT_REPORT_SIZE;
    }
    else if (packet.reportId == WHEEL_OUTPUT_LONG_ID) {
        expectedSize = WHEEL_OUTPUT_LONG_SIZE;
    }
    else {
        KdPrint(("HandleOutputReport: unknown report id 0x%x\n", packet.reportId));
        return STATUS_INVALID_PARAMETER;
    }

    if (packet.reportBufferLen < expectedSize) {
        KdPrint(("HandleOutputReport: invalid input buffer. id 0x%x size %d, expect %d\n",
                 packet.reportId, packet.reportBufferLen, expectedSize));
        return STATUS_INVALID_BUFFER_SIZE;
    }

    if (packet.reportId == WHEEL_OUTPUT_REPORT_ID) {
        const WHEEL_CONTROL_REPORT *control =
            (const WHEEL_CONTROL_REPORT *)packet.reportBuffer;

        if (control->ReportId == WHEEL_OUTPUT_REPORT_ID &&
            control->Magic[0] == WHEEL_CONTROL_MAGIC_0 &&
            control->Magic[1] == WHEEL_CONTROL_MAGIC_1 &&
            control->Magic[2] == WHEEL_CONTROL_MAGIC_2 &&
            control->Magic[3] == WHEEL_CONTROL_MAGIC_3 &&
            control->Version == WHEEL_CONTROL_VERSION &&
            control->State.Vendor == WHEEL_VENDOR_FLAGS &&
            (control->State.HatButtons[0] & 0x0F) == WHEEL_HAT_NULL) {
            RtlCopyMemory(&QueueContext->DeviceContext->InputReport.State,
                          &control->State,
                          sizeof(WHEEL_STATE));
            QueueContext->DeviceContext->InputReport.ReportId = WHEEL_INPUT_REPORT_ID;
            stateUpdated = TRUE;
        }
    }

    if (stateUpdated) {
        SubmitWheelState(QueueContext->DeviceContext, FALSE);
    }

    WdfRequestSetInformation(Request, expectedSize);
    return STATUS_SUCCESS;
}

NTSTATUS
WriteReport(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
/*++

Routine Description:

    Handles IOCTL_HID_WRITE_REPORT all the collection.

Arguments:

    QueueContext - The object context associated with the queue

    Request - Pointer to  Request Packet.

Return Value:

    NT status code.

--*/

{
    KdPrint(("WriteReport\n"));
    return HandleOutputReport(QueueContext, Request);
}


HRESULT
GetFeature(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
/*++

Routine Description:

    Handles IOCTL_HID_GET_FEATURE for all the collection.

Arguments:

    QueueContext - The object context associated with the queue

    Request - Pointer to  Request Packet.

Return Value:

    NT status code.

--*/
{
    UNREFERENCED_PARAMETER(QueueContext);
    UNREFERENCED_PARAMETER(Request);

    // The wheel report descriptor declares no feature reports.
    return STATUS_NOT_SUPPORTED;
}

NTSTATUS
SetFeature(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
/*++

Routine Description:

    Handles IOCTL_HID_SET_FEATURE for all the collection.
    For control collection (custom defined collection) it handles
    the user-defined control codes for sideband communication

Arguments:

    QueueContext - The object context associated with the queue

    Request - Pointer to Request Packet.

Return Value:

    NT status code.

--*/
{
    UNREFERENCED_PARAMETER(QueueContext);
    UNREFERENCED_PARAMETER(Request);

    // The wheel report descriptor declares no feature reports.
    return STATUS_NOT_SUPPORTED;
}

NTSTATUS
GetInputReport(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
/*++

Routine Description:

    Handles IOCTL_HID_GET_INPUT_REPORT for all the collection.

Arguments:

    QueueContext - The object context associated with the queue

    Request - Pointer to Request Packet.

Return Value:

    NT status code.

--*/
{
    NTSTATUS                status;
    HID_XFER_PACKET         packet;

    KdPrint(("GetInputReport\n"));

    status = RequestGetHidXferPacket_ToReadFromDevice(
                            Request,
                            &packet);
    if( !NT_SUCCESS(status) ) {
        return status;
    }

    //
    // HIDClass passes the whole report including its Report ID byte, both for
    // the joystick collection and for the two vendor collections.
    //
    switch (packet.reportId) {
    case WHEEL_INPUT_REPORT_ID:
        return RequestCopyFromBuffer(Request,
                                     &QueueContext->DeviceContext->InputReport,
                                     sizeof(WHEEL_INPUT_REPORT));
    case WHEEL_OUTPUT_REPORT_ID: {
        UCHAR vendorReport[WHEEL_OUTPUT_REPORT_SIZE];
        RtlZeroMemory(vendorReport, sizeof(vendorReport));
        vendorReport[0] = WHEEL_OUTPUT_REPORT_ID;
        return RequestCopyFromBuffer(Request, vendorReport, sizeof(vendorReport));
    }
    case WHEEL_OUTPUT_LONG_ID: {
        UCHAR longReport[WHEEL_OUTPUT_LONG_SIZE];
        RtlZeroMemory(longReport, sizeof(longReport));
        longReport[0] = WHEEL_OUTPUT_LONG_ID;
        return RequestCopyFromBuffer(Request, longReport, sizeof(longReport));
    }
    default:
        KdPrint(("GetInputReport: invalid report id 0x%x\n", packet.reportId));
        return STATUS_INVALID_PARAMETER;
    }
}


NTSTATUS
SetOutputReport(
    _In_  PQUEUE_CONTEXT    QueueContext,
    _In_  WDFREQUEST        Request
    )
/*++

Routine Description:

    Handles IOCTL_HID_SET_OUTPUT_REPORT for all the collection.

Arguments:

    QueueContext - The object context associated with the queue

    Request - Pointer to Request Packet.

Return Value:

    NT status code.

--*/
{
    KdPrint(("SetOutputReport\n"));
    return HandleOutputReport(QueueContext, Request);
}


NTSTATUS
GetStringId(
    _In_  WDFREQUEST        Request,
    _Out_ ULONG            *StringId,
    _Out_ ULONG            *LanguageId
    )
/*++

Routine Description:

    Helper routine to decode IOCTL_HID_GET_INDEXED_STRING and IOCTL_HID_GET_STRING.

Arguments:

    Request - Pointer to Request Packet.

Return Value:

    NT status code.

--*/
{
    NTSTATUS                status;
    ULONG                   inputValue;

#ifdef _KERNEL_MODE

    WDF_REQUEST_PARAMETERS  requestParameters;

    //
    // IOCTL_HID_GET_STRING:                      // METHOD_NEITHER
    // IOCTL_HID_GET_INDEXED_STRING:              // METHOD_OUT_DIRECT
    //
    // The string id (or string index) is passed in Parameters.DeviceIoControl.
    // Type3InputBuffer. However, Parameters.DeviceIoControl.InputBufferLength
    // was not initialized by hidclass.sys, therefore trying to access the
    // buffer with WdfRequestRetrieveInputMemory will fail
    //
    // Another problem with IOCTL_HID_GET_INDEXED_STRING is that METHOD_OUT_DIRECT
    // expects the input buffer to be Irp->AssociatedIrp.SystemBuffer instead of
    // Type3InputBuffer. That will also fail WdfRequestRetrieveInputMemory.
    //
    // The solution to the above two problems is to get Type3InputBuffer directly
    //
    // Also note that instead of the buffer's content, it is the buffer address
    // that was used to store the string id (or index)
    //

    WDF_REQUEST_PARAMETERS_INIT(&requestParameters);
    WdfRequestGetParameters(Request, &requestParameters);

    inputValue = PtrToUlong(
        requestParameters.Parameters.DeviceIoControl.Type3InputBuffer);

    status = STATUS_SUCCESS;

#else

    WDFMEMORY               inputMemory;
    size_t                  inputBufferLength;
    PVOID                   inputBuffer;

    //
    // mshidumdf.sys updates the IRP and passes the string id (or index) through
    // the input buffer correctly based on the IOCTL buffer type
    //

    status = WdfRequestRetrieveInputMemory(Request, &inputMemory);
    if( !NT_SUCCESS(status) ) {
        KdPrint(("WdfRequestRetrieveInputMemory failed 0x%x\n",status));
        return status;
    }
    inputBuffer = WdfMemoryGetBuffer(inputMemory, &inputBufferLength);

    //
    // make sure buffer is big enough.
    //
    if (inputBufferLength < sizeof(ULONG))
    {
        status = STATUS_INVALID_BUFFER_SIZE;
        KdPrint(("GetStringId: invalid input buffer. size %d, expect %d\n",
                            (int)inputBufferLength, (int)sizeof(ULONG)));
        return status;
    }

    inputValue = (*(PULONG)inputBuffer);

#endif

    //
    // The least significant two bytes of the INT value contain the string id.
    //
    *StringId = (inputValue & 0x0ffff);

    //
    // The most significant two bytes of the INT value contain the language
    // ID (for example, a value of 1033 indicates English).
    //
    *LanguageId = (inputValue >> 16);

    return status;
}


NTSTATUS
GetIndexedString(
    _In_  WDFREQUEST        Request
    )
/*++

Routine Description:

    Handles IOCTL_HID_GET_INDEXED_STRING

Arguments:

    Request - Pointer to Request Packet.

Return Value:

    NT status code.

--*/
{
    NTSTATUS                status;
    ULONG                   languageId, stringIndex;

    status = GetStringId(Request, &stringIndex, &languageId);

    // While we don't use the language id, some minidrivers might.
    //
    UNREFERENCED_PARAMETER(languageId);

    if (NT_SUCCESS(status)) {

        if (stringIndex != WHEEL_DEVICE_STRING_INDEX)
        {
            status = STATUS_INVALID_PARAMETER;
            KdPrint(("GetString: unkown string index %d\n", stringIndex));
            return status;
        }

        status = RequestCopyFromBuffer(Request, WHEEL_DEVICE_STRING, sizeof(WHEEL_DEVICE_STRING));
    }
    return status;
}


NTSTATUS
GetString(
    _In_  WDFREQUEST        Request
    )
/*++

Routine Description:

    Handles IOCTL_HID_GET_STRING.

Arguments:

    Request - Pointer to Request Packet.

Return Value:

    NT status code.

--*/
{
    NTSTATUS                status;
    ULONG                   languageId, stringId;
    size_t                  stringSizeCb;
    PWSTR                   string;

    status = GetStringId(Request, &stringId, &languageId);

    // While we don't use the language id, some minidrivers might.
    //
    UNREFERENCED_PARAMETER(languageId);

    if (!NT_SUCCESS(status)) {
        return status;
    }

    switch (stringId){
    case HID_STRING_ID_IMANUFACTURER:
        stringSizeCb = sizeof(WHEEL_MANUFACTURER_STRING);
        string = WHEEL_MANUFACTURER_STRING;
        break;
    case HID_STRING_ID_IPRODUCT:
        stringSizeCb = sizeof(WHEEL_PRODUCT_STRING);
        string = WHEEL_PRODUCT_STRING;
        break;
    case HID_STRING_ID_ISERIALNUMBER:
        stringSizeCb = sizeof(WHEEL_SERIAL_STRING);
        string = WHEEL_SERIAL_STRING;
        break;
    default:
        status = STATUS_INVALID_PARAMETER;
        KdPrint(("GetString: unkown string id %d\n", stringId));
        return status;
    }

    status = RequestCopyFromBuffer(Request, string, stringSizeCb);
    return status;
}


NTSTATUS
ManualQueueCreate(
    _In_  WDFDEVICE         Device,
    _Out_ WDFQUEUE          *Queue
    )
/*++
Routine Description:

    This function creates a manual I/O queue to receive IOCTL_HID_READ_REPORT
    forwarded from the device's default queue handler.

    It also creates a periodic timer to re-send the latest wheel state to
    any pending HID read request. The timer does two things:

    - Gets the first report to a game as soon as it opens the wheel, even
      before the client pushes a new state.
    - Keeps the HID input stream alive if the client stops writing.

    The real steering updates are pushed immediately from WriteReport().

    The workflow is like this:

    - Hidclass.sys sends an ioctl to the minidriver to read an input report.

    - The request reaches the driver's default queue and is forwarded to the
      manual queue. HIDClass keeps several read requests outstanding (8 have
      been observed); SubmitWheelState() completes exactly one of them per
      report so HIDClass does not queue duplicate copies of the same state.

    - WriteReport() (client push) or EvtTimerFunc() completes the pending
      read request with the current 10-byte WHEEL_INPUT_REPORT.

    - Hidclass gets notified for the read request completion and returns
      data to the caller.

    On the other hand, for IOCTL_HID_WRITE_REPORT request, the driver simply
    stores the newest state and completes the request immediately.

Arguments:

    Device - Handle to a framework device object.

    Queue - Output pointer to a framework I/O queue handle, on success.

Return Value:

    NTSTATUS

--*/
{
    NTSTATUS                status;
    WDF_IO_QUEUE_CONFIG     queueConfig;
    WDF_OBJECT_ATTRIBUTES   queueAttributes;
    WDFQUEUE                queue;
    PMANUAL_QUEUE_CONTEXT   queueContext;
    WDF_TIMER_CONFIG        timerConfig;
    WDF_OBJECT_ATTRIBUTES   timerAttributes;
    ULONG                   timerPeriodInMilliseconds = 10;

    WDF_IO_QUEUE_CONFIG_INIT(
                            &queueConfig,
                            WdfIoQueueDispatchManual);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(
                            &queueAttributes,
                            MANUAL_QUEUE_CONTEXT);

    status = WdfIoQueueCreate(
                            Device,
                            &queueConfig,
                            &queueAttributes,
                            &queue);

    if( !NT_SUCCESS(status) ) {
        KdPrint(("WdfIoQueueCreate failed 0x%x\n",status));
        return status;
    }

    queueContext = GetManualQueueContext(queue);
    queueContext->Queue         = queue;
    queueContext->DeviceContext = GetDeviceContext(Device);

    WDF_TIMER_CONFIG_INIT_PERIODIC(
                            &timerConfig,
                            EvtTimerFunc,
                            timerPeriodInMilliseconds);

    WDF_OBJECT_ATTRIBUTES_INIT(&timerAttributes);
    timerAttributes.ParentObject = queue;
    status = WdfTimerCreate(&timerConfig,
                            &timerAttributes,
                            &queueContext->Timer);

    if( !NT_SUCCESS(status) ) {
        KdPrint(("WdfTimerCreate failed 0x%x\n",status));
        return status;
    }

    WdfTimerStart(queueContext->Timer, WDF_REL_TIMEOUT_IN_MS(timerPeriodInMilliseconds));

    *Queue = queue;

    return status;
}

VOID
EvtTimerFunc(
    _In_  WDFTIMER          Timer
    )
/*++
Routine Description:

    This periodic timer callback completes any pending HID read request in
    the manual queue with the current wheel state.

Arguments:

    Timer - Handle to a timer object that was obtained from WdfTimerCreate.

Return Value:

    VOID

--*/
{
    WDFQUEUE                queue;
    PMANUAL_QUEUE_CONTEXT   queueContext;

    queue = (WDFQUEUE)WdfTimerGetParentObject(Timer);
    queueContext = GetManualQueueContext(queue);

    if (queueContext->DeviceContext->TimerTicksSinceSubmit < WHEEL_KEEPALIVE_TIMER_TICKS) {
        queueContext->DeviceContext->TimerTicksSinceSubmit++;
    }

    SubmitWheelState(
        queueContext->DeviceContext,
        (BOOLEAN)(queueContext->DeviceContext->TimerTicksSinceSubmit >= WHEEL_KEEPALIVE_TIMER_TICKS));
}

NTSTATUS
CheckRegistryForDescriptor(
        WDFDEVICE Device
        )
/*++

Routine Description:

    Read "ReadFromRegistry" key value from device parameters in the registry.

Arguments:

    device - pointer to a device object.

Return Value:

    NT status code.

--*/

{
    WDFKEY          hKey = NULL;
    NTSTATUS        status;
    UNICODE_STRING  valueName;
    ULONG           value;

    status = WdfDeviceOpenRegistryKey(Device,
                                  PLUGPLAY_REGKEY_DEVICE,
                                  KEY_READ,
                                  WDF_NO_OBJECT_ATTRIBUTES,
                                  &hKey);
    if (NT_SUCCESS(status)) {

        RtlInitUnicodeString(&valueName, L"ReadFromRegistry");

        status = WdfRegistryQueryULong (hKey,
                                  &valueName,
                                  &value);

        if (NT_SUCCESS (status)) {
            if (value == 0) {
                status = STATUS_UNSUCCESSFUL;
            }
        }

        WdfRegistryClose(hKey);
    }

    return status;
}

NTSTATUS
ReadDescriptorFromRegistry(
        WDFDEVICE Device
        )
/*++

Routine Description:

    Read HID report descriptor from registry

Arguments:

    device - pointer to a device object.

Return Value:

    NT status code.

--*/
{
    WDFKEY          hKey = NULL;
    NTSTATUS        status;
    UNICODE_STRING  valueName;
    WDFMEMORY       memory;
    size_t          bufferSize;
    PVOID           reportDescriptor;
    PDEVICE_CONTEXT deviceContext;
    WDF_OBJECT_ATTRIBUTES   attributes;

    deviceContext = GetDeviceContext(Device);

    status = WdfDeviceOpenRegistryKey(Device,
                                  PLUGPLAY_REGKEY_DEVICE,
                                  KEY_READ,
                                  WDF_NO_OBJECT_ATTRIBUTES,
                                  &hKey);

    if (NT_SUCCESS(status)) {

        RtlInitUnicodeString(&valueName, L"MyReportDescriptor");

        WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
        attributes.ParentObject = Device;

        status = WdfRegistryQueryMemory (hKey,
                                  &valueName,
                                  NonPagedPool,
                                  &attributes,
                                  &memory,
                                  NULL);

        if (NT_SUCCESS (status)) {

            reportDescriptor = WdfMemoryGetBuffer(memory, &bufferSize);

            KdPrint(("No. of report descriptor bytes copied: %d\n", (INT) bufferSize));

            //
            // Store the registry report descriptor in the device extension
            //
            deviceContext->ReadReportDescFromRegistry = TRUE;
            deviceContext->ReportDescriptor = reportDescriptor;
            deviceContext->HidDescriptor.DescriptorList[0].wReportLength = (USHORT)bufferSize;
        }

        WdfRegistryClose(hKey);
    }

    return status;
}


using System;
using System.Threading;
using HIDrogen.Imports;
using HIDrogen.Imports.Windows;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.LowLevel;

// XUSB open specification:
// https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-xusbi/c79474e7-3968-43d1-8d2f-175d47bef43e

namespace HIDrogen.Backend
{
    using static libusb;

    /// <summary>
    /// A wired Xbox 360 (XUSB) device, such as a controller, guitar, or drumkit.
    /// Each wired device is its own backend with exactly one input device.
    /// </summary>
    internal class X360WiredController : CustomInputBackend<X360WiredController>
    {
        private const int kMaxInputLength = 32;

        // Output report: 0x01 = LED, 0x03 = report length, then LED state
        private const byte kOutputLedRequest = 0x01;

        private static readonly XInputCapabilities s_DefaultCapabilities = new XInputCapabilities()
        {
            type = XInputDeviceType.Gamepad,
            subType = XInputDeviceSubType.Gamepad,
            flags = 0,
            gamepad = new XInputGamepad()
            {
                buttons = (XInputButton)0xFFFF,
                leftTrigger = 0xFF,
                rightTrigger = 0xFF,
                leftStickX = unchecked((short)0xFFC0),
                leftStickY = unchecked((short)0xFFC0),
                rightStickX = unchecked((short)0xFFC0),
                rightStickY = unchecked((short)0xFFC0),
            },
            vibration = new XInputVibration()
            {
                leftMotor = 0xFF,
                rightMotor = 0xFF,
            },
        };

        private libusb_device_handle m_Handle;

        private Thread m_Thread;
        private EventWaitHandle m_ThreadStop = new EventWaitHandle(false, EventResetMode.ManualReset);

        private readonly int m_InterfaceIndex;
        private readonly byte m_InEndpoint;
        private readonly byte m_OutEndpoint;

        private XInputCapabilities m_Capabilities = s_DefaultCapabilities;
        private volatile InputDevice m_Device;

        private X360WiredController(
            libusb_device_handle handle,
            int interfaceIndex,
            byte inEndpoint,
            byte outEndpoint,
            XInputDeviceSubType subType
        )
        {
            m_Handle = handle;
            m_InterfaceIndex = interfaceIndex;
            m_InEndpoint = inEndpoint;
            m_OutEndpoint = outEndpoint;

            m_Capabilities.subType = subType;
        }

        protected override void OnStart()
        {
            base.OnStart();

            // Unlike wireless controllers, all the needed information is available up-front
            QueueDeviceAdd(new InputDeviceDescription()
            {
                interfaceName = XInputBackend.InterfaceName,
                capabilities = JsonUtility.ToJson(m_Capabilities),
            }, null);

            SetLED(X360LedState.Player1);

            m_Thread = new Thread(PollThread) { IsBackground = true };
            m_Thread.Start();
        }

        protected override void OnDispose()
        {
            m_ThreadStop?.Set();

            m_Thread?.Join();
            m_Thread = null;

            m_ThreadStop?.Dispose();
            m_ThreadStop = null;

            m_Device = null;

            if (m_Handle != null)
            {
                var result = libusb_release_interface(m_Handle, m_InterfaceIndex);
                libusb_checkerror(result, "Failed to release USB device interface");

                m_Handle.Dispose();
                m_Handle = null;
            }
        }

        public static unsafe bool Probe(
            in libusb_temp_device device,
            libusb_device_handle handle,
            in libusb_device_descriptor descriptor,
            out X360WiredController controller
        )
        {
            controller = null;

            // Only one configuration is expected
            if (descriptor.bNumConfigurations != 1)
            {
                return false;
            }

            // Use the (only) configuration descriptor rather than the active one,
            // as on macOS the device is left unconfigured when no driver claims it
            var result = libusb_get_config_descriptor(device, 0, out var config);
            if (!libusb_checkerror(result, "Failed to get configuration descriptor"))
            {
                return false;
            }

            int ifIndex = -1;
            byte inEndpoint = 0;
            byte outEndpoint = 0;
            var subType = XInputDeviceSubType.Unknown;
            try
            {
                for (int i = 0; i < config->bNumInterfaces; i++)
                {
                    if (ReadControllerDescriptor(config->interfaces[i], out inEndpoint, out outEndpoint, out subType))
                    {
                        ifIndex = i;
                        break;
                    }
                }
            }
            finally
            {
                libusb_free_config_descriptor(config);
            }

            if (ifIndex < 0)
            {
                return false;
            }

            result = libusb_set_auto_detach_kernel_driver(handle, true);
            libusb_checkerror(result, "Failed to detach USB device kernel driver");

            result = libusb_get_configuration(handle, out int configuration);
            if (libusb_checkerror(result, "Failed to get USB device configuration") && configuration != 1)
            {
                result = libusb_set_configuration(handle, 1);
                if (result != libusb_error.NOT_SUPPORTED && // Not all platforms support setting the configuration
                    !libusb_checkerror(result, "Failed to set USB device configuration"))
                {
                    return false;
                }
            }

            result = libusb_claim_interface(handle, ifIndex);
            if (!libusb_checkerror(result, "Failed to claim USB interface for wired X360 device"))
            {
                return false;
            }

            controller = new X360WiredController(handle, ifIndex, inEndpoint, outEndpoint, subType);
            return true;
        }

        private static unsafe bool ReadControllerDescriptor(
            in libusb_interface iface,
            out byte inEndpoint,
            out byte outEndpoint,
            out XInputDeviceSubType subType
        )
        {
            inEndpoint = 0;
            outEndpoint = 0;
            subType = XInputDeviceSubType.Unknown;

            if (iface.num_altsetting < 1)
            {
                return false;
            }

            // Verify classes/protocol
            // Protocol 0x01 is for controller data on wired devices
            // (wireless receivers use 0x81, which is handled by X360Receiver)
            ref var ifDescriptor = ref *iface.altsetting;
            if (ifDescriptor.bInterfaceClass != libusb_class_code.VENDOR_SPEC ||
                ifDescriptor.bInterfaceSubClass != 0x5D ||
                ifDescriptor.bInterfaceProtocol != 0x01
            )
            {
                return false;
            }

            // Find the XUSB wired interface descriptor, which contains the device subtype:
            // bLength, bDescriptorType (0x21), bcdXUSB (2 bytes), bSubType, ...
            bool descriptorFound = false;
            for (int extraPos = 0; extraPos + 1 < ifDescriptor.extra_length;)
            {
                byte* descPtr = ifDescriptor.extra + extraPos;
                byte bLength = descPtr[0];
                if (bLength < 2 || extraPos + bLength > ifDescriptor.extra_length)
                {
                    break;
                }

                byte bDescriptorType = descPtr[1];
                if (bDescriptorType == 0x21 && bLength >= 5)
                {
                    ushort bcdXUSB = (ushort)((descPtr[3] << 8) | descPtr[2]);
                    if (bcdXUSB == 0x0100 || bcdXUSB == 0x0110)
                    {
                        subType = (XInputDeviceSubType)(descPtr[4] & 0x7F);
                        descriptorFound = true;
                        break;
                    }
                }

                extraPos += bLength;
            }

            if (!descriptorFound)
            {
                return false;
            }

            for (int epIndex = 0; epIndex < ifDescriptor.bNumEndpoints; epIndex++)
            {
                ref var epDescriptor = ref ifDescriptor.endpoints[epIndex];
                const byte LIBUSB_TRANSFER_TYPE_INTERRUPT = 0x03;
                if ((epDescriptor.bmAttributes & 0x03) != LIBUSB_TRANSFER_TYPE_INTERRUPT)
                {
                    continue;
                }

                if ((epDescriptor.bEndpointAddress & 0x80) == (byte)libusb_endpoint_direction.IN)
                {
                    if (inEndpoint == 0)
                        inEndpoint = epDescriptor.bEndpointAddress;
                }
                else
                {
                    if (outEndpoint == 0)
                        outEndpoint = epDescriptor.bEndpointAddress;
                }
            }

            // The output endpoint is optional (only used for LEDs/rumble)
            return inEndpoint != 0;
        }

        private void PollThread()
        {
            var payload = new byte[kMaxInputLength];

            const int retryThreshold = 3;
            int errorCount = 0;

            while (!m_ThreadStop.WaitOne(0))
            {
                var result = libusb_interrupt_transfer(m_Handle, m_InEndpoint, payload, out int actualLength, 100);
                switch (result)
                {
                    case libusb_error.SUCCESS:
                        break;
                    case libusb_error.TIMEOUT:
                        continue;
                    case libusb_error.NO_DEVICE:
                        return;
                    default:
                    {
                        errorCount++;
                        if (errorCount >= retryThreshold)
                        {
                            libusb_logerror(result, "Failed to receive wired X360 transfer");
                            return;
                        }
                        continue;
                    }
                }

                errorCount = 0;

                // Input report: 0x00 report ID, 0x14 report length, then 18 bytes of gamepad state
                // (12 bytes of XINPUT_GAMEPAD followed by 6 reserved bytes, same as wireless controllers)
                if (actualLength < 20 || payload[0] != 0x00 || payload[1] != 0x14)
                {
                    // Other reports (LED status, etc.) are ignored
                    continue;
                }

                var device = m_Device;
                if (device != null)
                {
                    QueueStateEvent(device, XInputGamepad.Format, payload, 2, 18);
                }
            }
        }

        public unsafe void SetLED(X360LedState ledState)
        {
            if (m_OutEndpoint == 0)
            {
                return;
            }

            byte* payload = stackalloc byte[3];
            payload[0] = kOutputLedRequest;
            payload[1] = 0x03;
            payload[2] = (byte)ledState;

            var result = libusb_interrupt_transfer(m_Handle, m_OutEndpoint, payload, 3, out _, 10);
            libusb_checkerror(result, "Failed to send wired X360 LED request");
        }

        public unsafe void SetRumble(byte highFreq, byte lowFreq)
        {
            if (m_OutEndpoint == 0)
            {
                return;
            }

            byte* payload = stackalloc byte[8];
            payload[0] = 0x00; // rumble
            payload[1] = 0x08; // length
            payload[2] = 0x00;
            payload[3] = lowFreq;
            payload[4] = highFreq;
            payload[5] = 0x00;
            payload[6] = 0x00;
            payload[7] = 0x00;

            var result = libusb_interrupt_transfer(m_Handle, m_OutEndpoint, payload, 8, out _, 10);
            libusb_checkerror(result, "Failed to send wired X360 rumble request");
        }

        protected override X360WiredController OnDeviceAdded(InputDevice device, IDisposable context)
        {
            m_Device = device;
            return this;
        }

        protected override void OnDeviceRemoved(X360WiredController device)
        {
            m_Device = null;
        }

        protected override unsafe long? OnDeviceCommand(X360WiredController device, InputDeviceCommand* command)
        {
            if (command->type == DualMotorRumbleCommand.Type)
            {
                var rumble = (DualMotorRumbleCommand*)command;
                byte lowFreq = (byte)(Mathf.Clamp(rumble->lowFrequencyMotorSpeed, 0f, 1f) * 255f);
                byte highFreq = (byte)(Mathf.Clamp(rumble->highFrequencyMotorSpeed, 0f, 1f) * 255f);
                SetRumble(highFreq, lowFreq);
                return InputDeviceCommand.GenericSuccess;
            }

            return null;
        }
    }
}

using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Devices.Properties;
using Windows.Win32.Foundation;
using Windows.Win32.System.Registry;

namespace ChingSerials.Core.Discovery.Native;

internal static unsafe class CfgMgr32PortEnumerator
{
    public static IReadOnlyList<PortDescriptor> EnumeratePorts()
    {
        var interfacePaths = GetComPortInterfacePaths();
        if (interfacePaths.Count == 0)
        {
            return [];
        }

        var descriptors = new List<PortDescriptor>(interfacePaths.Count);
        var seenPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var interfacePath in interfacePaths)
        {
            var descriptor = TryBuildDescriptor(interfacePath);
            if (descriptor is not null && seenPorts.Add(descriptor.PortName))
            {
                descriptors.Add(descriptor);
            }
        }

        descriptors.Sort(static (a, b) => DeviceIdentityParser.ComparePortNames(a.PortName, b.PortName));
        return descriptors;
    }

    private static List<string> GetComPortInterfacePaths()
    {
        var comPortGuid = PInvoke.GUID_DEVINTERFACE_COMPORT;
        var flags = CM_GET_DEVICE_INTERFACE_LIST_FLAGS.CM_GET_DEVICE_INTERFACE_LIST_PRESENT;

        var cr = PInvoke.CM_Get_Device_Interface_List_Size(out var bufferLen, in comPortGuid, null, flags);
        if (cr != CONFIGRET.CR_SUCCESS || bufferLen <= 1)
        {
            return [];
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = new char[bufferLen];
            fixed (char* ptr = buffer)
            {
                cr = PInvoke.CM_Get_Device_Interface_List(in comPortGuid, null, ptr, bufferLen, flags);
            }

            if (cr == CONFIGRET.CR_SUCCESS)
            {
                return ParseMultiSz(buffer);
            }

            if (cr != CONFIGRET.CR_BUFFER_SMALL)
            {
                return [];
            }

            cr = PInvoke.CM_Get_Device_Interface_List_Size(out bufferLen, in comPortGuid, null, flags);
            if (cr != CONFIGRET.CR_SUCCESS || bufferLen <= 1)
            {
                return [];
            }
        }

        return [];
    }

    private static PortDescriptor? TryBuildDescriptor(string interfacePath)
    {
        var instanceId = GetDeviceInterfaceStringProperty(interfacePath, PInvoke.DEVPKEY_Device_InstanceId);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        uint devInst;
        CONFIGRET cr;
        fixed (char* instancePtr = instanceId)
        {
            cr = PInvoke.CM_Locate_DevNode(
                out devInst,
                new PWSTR(instancePtr),
                CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL);
        }

        if (cr != CONFIGRET.CR_SUCCESS)
        {
            return null;
        }

        var portName = ReadPortNameFromRegistry(devInst);
        var friendlyName = GetDevNodeStringProperty(devInst, PInvoke.DEVPKEY_Device_FriendlyName);

        if (string.IsNullOrWhiteSpace(portName))
        {
            portName = TryExtractPortNameFromFriendlyName(friendlyName);
        }

        if (string.IsNullOrWhiteSpace(portName))
        {
            return null;
        }

        var normalizedPort = DeviceIdentityParser.NormalizePortName(portName);
        var description = GetDevNodeStringProperty(devInst, PInvoke.DEVPKEY_Device_DeviceDesc);
        var manufacturer = GetDevNodeStringProperty(devInst, PInvoke.DEVPKEY_Device_Manufacturer);
        var driverName = GetDevNodeStringProperty(devInst, PInvoke.DEVPKEY_Device_DriverDesc);
        var locationPaths = GetDevNodeMultiStringProperty(devInst, PInvoke.DEVPKEY_Device_LocationPaths);
        var primaryLocation = locationPaths.Count > 0 ? locationPaths[0] : null;
        var parentInstanceId = TryGetParentDeviceId(devInst);

        var (isUsb, identity) = DeviceIdentityParser.Parse(
            normalizedPort,
            instanceId,
            parentInstanceId,
            primaryLocation);

        var resolvedFriendly = string.IsNullOrWhiteSpace(friendlyName)
            ? (string.IsNullOrWhiteSpace(description) ? normalizedPort : $"{description} ({normalizedPort})")
            : friendlyName.Trim();

        var displayName = DeviceIdentityParser.CleanDisplayName(friendlyName, normalizedPort, description);

        return new PortDescriptor(
            normalizedPort,
            resolvedFriendly,
            displayName,
            description,
            manufacturer,
            driverName,
            instanceId,
            isUsb,
            identity);
    }

    private static string? GetDeviceInterfaceStringProperty(string interfacePath, in DEVPROPKEY key)
    {
        uint bufferSize = 0;
        var cr = PInvoke.CM_Get_Device_Interface_Property(
            interfacePath,
            in key,
            out var propType,
            null,
            ref bufferSize,
            0);

        if (cr != CONFIGRET.CR_BUFFER_SMALL || bufferSize == 0)
        {
            return null;
        }

        var buffer = new byte[bufferSize];
        fixed (byte* ptr = buffer)
        {
            cr = PInvoke.CM_Get_Device_Interface_Property(
                interfacePath,
                in key,
                out propType,
                ptr,
                ref bufferSize,
                0);
        }

        if (cr != CONFIGRET.CR_SUCCESS || propType != DEVPROPTYPE.DEVPROP_TYPE_STRING)
        {
            return null;
        }

        return DecodeNullTerminatedUtf16(buffer, (int)bufferSize);
    }

    private static string? GetDevNodeStringProperty(uint devInst, in DEVPROPKEY key)
    {
        uint bufferSize = 0;
        var cr = PInvoke.CM_Get_DevNode_Property(
            devInst,
            in key,
            out var propType,
            null,
            ref bufferSize,
            0);

        if (cr != CONFIGRET.CR_BUFFER_SMALL || bufferSize == 0)
        {
            return null;
        }

        var buffer = new byte[bufferSize];
        fixed (byte* ptr = buffer)
        {
            cr = PInvoke.CM_Get_DevNode_Property(
                devInst,
                in key,
                out propType,
                ptr,
                ref bufferSize,
                0);
        }

        if (cr != CONFIGRET.CR_SUCCESS || propType != DEVPROPTYPE.DEVPROP_TYPE_STRING)
        {
            return null;
        }

        return DecodeNullTerminatedUtf16(buffer, (int)bufferSize);
    }

    private static List<string> GetDevNodeMultiStringProperty(uint devInst, in DEVPROPKEY key)
    {
        uint bufferSize = 0;
        var cr = PInvoke.CM_Get_DevNode_Property(
            devInst,
            in key,
            out var propType,
            null,
            ref bufferSize,
            0);

        if (cr != CONFIGRET.CR_BUFFER_SMALL || bufferSize == 0)
        {
            return [];
        }

        var buffer = new byte[bufferSize];
        fixed (byte* ptr = buffer)
        {
            cr = PInvoke.CM_Get_DevNode_Property(
                devInst,
                in key,
                out propType,
                ptr,
                ref bufferSize,
                0);
        }

        if (cr != CONFIGRET.CR_SUCCESS)
        {
            return [];
        }

        if (propType == DEVPROPTYPE.DEVPROP_TYPE_STRING)
        {
            var single = DecodeNullTerminatedUtf16(buffer, (int)bufferSize);
            return string.IsNullOrWhiteSpace(single) ? [] : [single];
        }

        if (propType != DEVPROPTYPE.DEVPROP_TYPE_STRING_LIST)
        {
            return [];
        }

        var charCount = (int)(bufferSize / sizeof(char));
        var chars = MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, charCount * sizeof(char)));
        return ParseMultiSz(chars);
    }

    private static string? TryGetParentDeviceId(uint devInst)
    {
        if (PInvoke.CM_Get_Parent(out var parentInst, devInst, 0) != CONFIGRET.CR_SUCCESS)
        {
            return null;
        }

        return GetDevNodeStringProperty(parentInst, PInvoke.DEVPKEY_Device_InstanceId);
    }

    private static string? ReadPortNameFromRegistry(uint devInst)
    {
        var cr = PInvoke.CM_Open_DevNode_Key(
            devInst,
            (uint)REG_SAM_FLAGS.KEY_READ,
            0,
            PInvoke.RegDisposition_OpenExisting,
            out var safeKeyHandle,
            PInvoke.CM_REGISTRY_HARDWARE);

        using (safeKeyHandle)
        {
            if (cr != CONFIGRET.CR_SUCCESS || safeKeyHandle is null || safeKeyHandle.IsInvalid)
            {
                return null;
            }

            try
            {
                using var regKey = RegistryKey.FromHandle(safeKeyHandle);
                return regKey.GetValue("PortName") as string;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Device node was torn down mid-enumeration.
                return null;
            }
        }
    }

    private static string? TryExtractPortNameFromFriendlyName(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return null;
        }

        var openParen = friendlyName.LastIndexOf('(');
        var closeParen = friendlyName.LastIndexOf(')');
        if (openParen >= 0 && closeParen > openParen + 1)
        {
            var candidate = friendlyName[(openParen + 1)..closeParen].Trim();
            if (candidate.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? DecodeNullTerminatedUtf16(byte[] buffer, int byteCount)
    {
        var charCount = byteCount / sizeof(char);
        if (charCount == 0)
        {
            return null;
        }

        var chars = MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, charCount * sizeof(char)));
        var nulIndex = chars.IndexOf('\0');
        var slice = nulIndex >= 0 ? chars[..nulIndex] : chars;
        return slice.Length == 0 ? null : new string(slice);
    }

    private static List<string> ParseMultiSz(ReadOnlySpan<char> chars)
    {
        var list = new List<string>();
        var start = 0;

        while (start < chars.Length)
        {
            var relEnd = chars[start..].IndexOf('\0');
            if (relEnd < 0)
            {
                if (start < chars.Length)
                {
                    list.Add(new string(chars[start..]));
                }

                break;
            }

            if (relEnd == 0)
            {
                break;
            }

            list.Add(new string(chars.Slice(start, relEnd)));
            start += relEnd + 1;
        }

        return list;
    }
}

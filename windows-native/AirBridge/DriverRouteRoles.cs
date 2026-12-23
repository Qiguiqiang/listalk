using NAudio.CoreAudioApi;

namespace AirBridge;

// The INF supplies this property in EP\\0, independent of user-assigned endpoint
// names and system display language. It describes a route, not device security.


internal static class DriverRouteRoles
{
    private static readonly PropertyKey RoleKey = new(new Guid("3A76EC2D-02B4-43AE-8508-A34A4DF2C95D"), 2);
    internal static LisTalkRole Read(MMDevice d)
    {
        try
        {
            if (d.Properties.Contains(RoleKey))
            {
                int role = Convert.ToInt32(d.Properties[RoleKey].Value);
                if (role is >= 1 and <= 3) return (LisTalkRole)role;
            }
        }
        catch (System.Runtime.InteropServices.COMException) { } // Device removed during enumeration.
        catch (FormatException) { }
        catch (InvalidCastException) { }
        catch (OverflowException) { }
        return LisTalkRole.Other;
    }
}

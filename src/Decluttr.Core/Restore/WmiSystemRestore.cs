using System.Management;

namespace Decluttr.Core.Restore;

/// <summary>
/// System Restore through WMI (<c>root\default:SystemRestore</c>), as PowerShell's
/// Checkpoint-Computer does. Needs administrator rights.
/// </summary>
public sealed class WmiSystemRestore : ISystemRestore
{
    private const uint ApplicationUninstall = 1;
    private const uint BeginSystemChange = 100;
    private const int MaxDescription = 250;

    private static ManagementScope Scope() => new(@"\\.\root\default");

    public IReadOnlyList<RestorePointInfo> List()
    {
        using var searcher = new ManagementObjectSearcher(Scope(), new ObjectQuery("SELECT SequenceNumber, Description, CreationTime FROM SystemRestore"));
        using ManagementObjectCollection results = searcher.Get();

        var points = new List<RestorePointInfo>();
        foreach (ManagementBaseObject point in results)
        {
            using (point)
            {
                uint sequence = Convert.ToUInt32(point["SequenceNumber"]);
                string description = point["Description"] as string ?? string.Empty;
                DateTime created = ManagementDateTimeConverter.ToDateTime(point["CreationTime"] as string ?? string.Empty);
                points.Add(new RestorePointInfo(sequence, description, new DateTimeOffset(created)));
            }
        }

        return points;
    }

    public uint Create(string description)
    {
        using var restore = new ManagementClass(Scope(), new ManagementPath("SystemRestore"), null);
        using ManagementBaseObject input = restore.GetMethodParameters("CreateRestorePoint");
        input["Description"] = description.Length > MaxDescription ? description[..MaxDescription] : description;
        input["RestorePointType"] = ApplicationUninstall;
        input["EventType"] = BeginSystemChange;

        using ManagementBaseObject output = restore.InvokeMethod("CreateRestorePoint", input, null);
        return Convert.ToUInt32(output["ReturnValue"]);
    }
}

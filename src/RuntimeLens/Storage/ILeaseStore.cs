namespace RuntimeLens.Storage;

/// <summary>
/// Implemented by stores that several processes share. A lease lets one of them do a job that must not be done twice.
/// </summary>
internal interface ILeaseStore
{
    /// <summary>Takes or extends a lease. Returns <c>false</c> while another owner holds it.</summary>
    ValueTask<bool> TryAcquireLeaseAsync(string name, string owner, TimeSpan duration, CancellationToken cancellationToken = default);
}

using Microsoft.Xrm.Sdk;

namespace TALXIS.CLI.Platform.Dataverse.Application.Cmt;

internal sealed record CmtEntityRecords(string EntityLogicalName, IReadOnlyList<Entity> Records);

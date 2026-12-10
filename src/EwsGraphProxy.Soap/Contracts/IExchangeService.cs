using System.ServiceModel;
using EwsGraphProxy.Soap.Generated;

namespace EwsGraphProxy.Soap.Contracts;

/// <summary>
/// EWS service contract scoped to the 8 operations Dynamics CE Server-Side
/// Sync actually invokes. Unsupported operations result in SOAPAction routing
/// failure -> SoapCore returns an EWS-compliant fault.
///
/// Request/response types are the svcutil-generated MessageContracts from the
/// EWS WSDL (EwsGraphProxy.Soap.Generated.*, see Generated/EwsGenerated.cs).
/// </summary>
[ServiceContract(Namespace = EwsNamespaces.Messages, Name = "ExchangeServicePortType")]
public interface IExchangeService
{
    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/FindFolder",
        ReplyAction = "*")]
    FindFolderResponse FindFolder(FindFolderRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/FindItem",
        ReplyAction = "*")]
    FindItemResponse FindItem(FindItemRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/GetItem",
        ReplyAction = "*")]
    GetItemResponse GetItem(GetItemRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/GetAttachment",
        ReplyAction = "*")]
    GetAttachmentResponse GetAttachment(GetAttachmentRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/CreateItem",
        ReplyAction = "*")]
    CreateItemResponse CreateItem(CreateItemRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/CreateAttachment",
        ReplyAction = "*")]
    CreateAttachmentResponse CreateAttachment(CreateAttachmentRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/SendItem",
        ReplyAction = "*")]
    SendItemResponse SendItem(SendItemRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/SyncFolderHierarchy",
        ReplyAction = "*")]
    SyncFolderHierarchyResponse SyncFolderHierarchy(SyncFolderHierarchyRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/CreateFolder",
        ReplyAction = "*")]
    CreateFolderResponse CreateFolder(CreateFolderRequest request);

    [OperationContract(Action = "http://schemas.microsoft.com/exchange/services/2006/messages/GetUserConfiguration",
        ReplyAction = "*")]
    GetUserConfigurationResponse GetUserConfiguration(GetUserConfigurationRequest request);
}

using SteamKit2;
using SteamKit2.Internal;

namespace LancacheManager.Tests;

internal abstract class PicsListener(SteamApps apps) : IDebugNetworkListener
{
    public List<EMsg> Unanswered { get; } = [];

    public void OnIncomingNetworkMessage(EMsg msgType, byte[] bytes)
    {
    }

    public void OnOutgoingNetworkMessage(EMsg msgType, byte[] bytes)
    {
        PacketClientMsgProtobuf packet = new(msgType, bytes);
        switch (msgType)
        {
            case EMsg.ClientPICSChangesSinceRequest:
                AnswerChanges(new ClientMsgProtobuf<CMsgClientPICSChangesSinceRequest>(packet));
                break;
            case EMsg.ClientPICSAccessTokenRequest:
                Answer(EMsg.ClientPICSAccessTokenResponse, packet.SourceJobID, new CMsgClientPICSAccessTokenResponse());
                break;
            case EMsg.ClientPICSProductInfoRequest:
                AnswerApps(new ClientMsgProtobuf<CMsgClientPICSProductInfoRequest>(packet));
                break;
            case EMsg.ClientLogOff:
                break;
            default:
                Unanswered.Add(msgType);
                break;
        }
    }

    protected abstract void AnswerChanges(ClientMsgProtobuf<CMsgClientPICSChangesSinceRequest> request);

    protected abstract void AnswerApps(ClientMsgProtobuf<CMsgClientPICSProductInfoRequest> request);

    internal void Answer<TBody>(EMsg type, JobID requestJob, TBody body) where TBody : ProtoBuf.IExtensible, new()
    {
        ClientMsgProtobuf<TBody> response = new(type) { TargetJobID = requestJob };
        response.Body = body;
        apps.HandleMsg(new PacketClientMsgProtobuf(type, response.Serialize()));
    }
}

namespace TGame;

public static class ServerLogEvents
{
    public const string WorldPartitionChanged = "WORLD_PARTITION_CHANGED";
    public const string InitStepCompleted = "INIT_STEP_COMPLETED";
    public const string Listen = "LISTEN";
    public const string BrowserListen = "BROWSER_LISTEN";
    public const string ProcessFailed = "PROCESS_FAILED";
    public const string ProcessReady = "PROCESS_READY";
    public const string ZkRegister = "ZK_REGISTER";
    public const string ZkDiscover = "ZK_DISCOVER";
    public const string LinkUp = "LINK_UP";
    public const string LinksReady = "LINKS_READY";
    public const string UnmatchedReply = "UNMATCHED_REPLY";
    public const string PeerNoticeDropped = "PEER_NOTICE_DROPPED";
    public const string PeerNoticeFailed = "PEER_NOTICE_FAILED";
    public const string EntityNoticeFailed = "ENTITY_NOTICE_FAILED";
    public const string FinalSaveFailed = "ENTITY_FINAL_SAVE_FAILED";
    public const string BroadcastDeliveryFailed = "BROADCAST_DELIVERY_FAILED";
}

public static class ServerLogFields
{
    public const string Time = "time";
    public const string Level = "level";
    public const string Event = "ev";
    public const string Role = "role";
    public const string Instance = "instance";
    public const string Pid = "pid";
    public const string Peer = "peer";
    public const string Id = "id";
    public const string Entity = "entity";
    public const string Link = "link";
    public const string Detail = "detail";
}

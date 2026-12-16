namespace TGame;

// 枚举值写入雪花 ID，新增类型时不能改变已有编号。
public enum ProcessType
{
    GateSvr = 0,
    LoginSvr = 1,
    BaseSvr = 2,
    SceneSvr = 3,
    RouterSvr = 4,
    DBMgrSvr = 5,
    ProfileSvr = 6,
    GMSvr = 7
}

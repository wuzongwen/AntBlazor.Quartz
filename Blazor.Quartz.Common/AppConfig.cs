using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Talk.Extensions;

namespace Blazor.Quartz.Common
{
    public static class AppConfig
    {
        public static string DbProviderName => ConfigurationManager.GetTryConfig("DbConfig:dbProviderName");
        public static string ConnectionString => ConfigurationManager.GetTryConfig("DbConfig:connectionString");
        public static string DingTalkRobot => ConfigurationManager.GetTryConfig("DingTalkRobot");
        public static string DingTalkWebHook => ConfigurationManager.GetTryConfig("DingTalkRobot:Webhook");
        public static string DingTalkKeyWord => ConfigurationManager.GetTryConfig("DingTalkRobot:Keyword");
        public static string ApiHost => ConfigurationManager.GetTryConfig("SysConfig:ApiHost");
        public static string ServiceName => ConfigurationManager.GetTryConfig("SysConfig:ServiceName");
        public static string DisplayName => ConfigurationManager.GetTryConfig("SysConfig:DisplayName");
        public static string Description => ConfigurationManager.GetTryConfig("SysConfig:Description");
        public static int RunLogStorageDays => Convert.ToInt32(ConfigurationManager.GetTryConfig("SysConfig:RunLogStorageDays","7"));
        public static bool AutoClearnLog => Convert.ToBoolean(ConfigurationManager.GetTryConfig("SysConfig:AutoClearnLog","false"));
        public static string CheckJobCron => ConfigurationManager.GetTryConfig("CronConfig:CheckJobCron");
        public static string ReportJobCron => ConfigurationManager.GetTryConfig("CronConfig:ReportJobCron"); 
        public static string ClearnLogJobCron => ConfigurationManager.GetTryConfig("CronConfig:ClearnLogJobCron");
        public static int WarnTime => Convert.ToInt32(ConfigurationManager.GetTryConfig("SysConfig:WarnTime", "30"));
        public static int DefaultJobTimeout => Convert.ToInt32(ConfigurationManager.GetTryConfig("SysConfig:DefaultJobTimeout", "3600"));
        public static int QuartzMaxConcurrency => Math.Max(2, Convert.ToInt32(ConfigurationManager.GetTryConfig("Quartz:MaxConcurrency", "20")));
        /// <summary>
        /// 获取 Cron 调度时区，兼容 Windows 和 Linux 的中国标准时区标识。
        /// </summary>
        public static TimeZoneInfo CronTimeZone
        {
            get
            {
                var timeZoneId = ConfigurationManager.GetTryConfig("Quartz:TimeZoneId", "Asia/Shanghai");
                // 使用系统原生标识，避免旧版 Windows Server 缺少 ICU 时区映射。
                if (string.Equals(timeZoneId, "Asia/Shanghai", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(timeZoneId, "China Standard Time", StringComparison.OrdinalIgnoreCase))
                {
                    timeZoneId = OperatingSystem.IsWindows() ? "China Standard Time" : "Asia/Shanghai";
                }

                return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            }
        }
        public static int InfiniteTimeoutMaxConcurrency => Math.Max(1, Math.Min(Convert.ToInt32(ConfigurationManager.GetTryConfig("Quartz:InfiniteTimeoutMaxConcurrency", "2")), QuartzMaxConcurrency - 1));
        /// <summary>
        /// 默认管理员账号（仅在管理员表为空时用于初始化）
        /// </summary>
        public static string DefaultAdminUser => ConfigurationManager.GetTryConfig("SysConfig:DefaultAdminUser", "admin");
        /// <summary>
        /// 默认管理员密码（仅在管理员表为空时用于初始化）
        /// </summary>
        public static string DefaultAdminPassword => ConfigurationManager.GetTryConfig("SysConfig:DefaultAdminPassword", "123456");
    }
}

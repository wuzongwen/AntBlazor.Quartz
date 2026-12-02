using Blazor.Quartz.Common;
using Blazor.Quartz.Common.DingTalkRobot.Robot;
using Blazor.Quartz.Core.Const;
using Blazor.Quartz.Core.Dapper;
using Blazor.Quartz.Core.Entity;
using Blazor.Quartz.Core.Repositories;
using Blazor.Quartz.Core.Service.App.Dto;
using Blazor.Quartz.Core.Service.App.Enum;
using Blazor.Quartz.Core.Service.Base.Dto;
using Blazor.Quartz.Core.Service.Timer.Dto;
using Blazor.Quartz.Core.Service.Timer.Enum;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using Quartz.Impl;
using Quartz.Impl.AdoJobStore;
using Quartz.Impl.AdoJobStore.Common;
using Quartz.Impl.Matchers;
using Quartz.Impl.Triggers;
using Quartz.Simpl;
using Quartz.Util;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Quartz.Spi;

namespace Blazor.Quartz.Core.Service.Timer
{
    /// <summary>
    /// 调度中心 [单例]
    /// </summary>
    public class SchedulerCenter
    {
        private readonly IServiceProvider _serviceProvider;

        /// <summary>
        /// 数据连接
        /// </summary>
        private IDbProvider dbProvider;
        /// <summary>
        /// ADO 数据类型
        /// </summary>
        private string driverDelegateType;

        // Constructor used by DI - accepts IServiceProvider so we can create jobs via DI
        public SchedulerCenter(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
            InitDriverDelegateType();
            dbProvider = new DbProvider(AppConfig.DbProviderName, AppConfig.ConnectionString);
        }

        // Parameterless constructor kept for compatibility if needed
        public SchedulerCenter()
        {
            InitDriverDelegateType();
            dbProvider = new DbProvider(AppConfig.DbProviderName, AppConfig.ConnectionString);
        }

        /// <summary>
        /// 初始化DriverDelegateType
        /// </summary>
        private void InitDriverDelegateType()
        {
            switch (AppConfig.DbProviderName)
            {
                case "SQLite-Microsoft":
                case "SQLite":
                    driverDelegateType = typeof(SQLiteDelegate).AssemblyQualifiedName;
                    break;
                case "MySql":
                    driverDelegateType = typeof(MySQLDelegate).AssemblyQualifiedName;
                    break;
                case "OracleODPManaged":
                    driverDelegateType = typeof(OracleDelegate).AssemblyQualifiedName;
                    break;
                case "SqlServer":
                case "SQLServerMOT":
                    driverDelegateType = typeof(SqlServerDelegate).AssemblyQualifiedName;
                    break;
                case "Npgsql":
                    driverDelegateType = typeof(PostgreSQLDelegate).AssemblyQualifiedName;
                    break;
                case "Firebird":
                    driverDelegateType = typeof(FirebirdDelegate).AssemblyQualifiedName;
                    break;
                default:
                    throw new Exception("dbProviderName unreasonable");
            }
        }

        /// <summary>
        /// 初始化数据库表
        /// </summary>
        /// <returns></returns>
        private async Task InitDBTableAsync()
        {
            //如果不存在sqlite数据库，则创建
            //TODO 其他数据源...
            if (driverDelegateType.Equals(typeof(SQLiteDelegate).AssemblyQualifiedName) ||
                driverDelegateType.Equals(typeof(SqlServerDelegate).AssemblyQualifiedName) ||
                driverDelegateType.Equals(typeof(MySQLDelegate).AssemblyQualifiedName) ||
                driverDelegateType.Equals(typeof(PostgreSQLDelegate).AssemblyQualifiedName))
            {
                IRepositorie repositorie = RepositorieFactory.CreateRepositorie(driverDelegateType, dbProvider);
                await repositorie?.InitTable();
            }
        }

        /// <summary>
        /// 调度器
        /// </summary>
        private IScheduler scheduler;

        /// <summary>
        /// 初始化Scheduler
        /// </summary>
        private async Task InitSchedulerAsync()
        {
            if (scheduler == null)
            {
                DBConnectionManager.Instance.AddConnectionProvider("default", dbProvider);
                var serializer = new JsonObjectSerializer();
                serializer.Initialize();
                var jobStore = new JobStoreTX
                {
                    DataSource = "default",
                    TablePrefix = QuartzConstant.TablePrefix,
                    InstanceId = "AUTO",
                    DriverDelegateType = driverDelegateType,
                    ObjectSerializer = serializer
                };
                DirectSchedulerFactory.Instance.CreateScheduler("bennyScheduler", "AUTO", new DefaultThreadPool
                {
                    MaxConcurrency = AppConfig.QuartzMaxConcurrency
                }, jobStore);
                scheduler = await SchedulerRepository.Instance.Lookup("bennyScheduler");

                // If we have an IServiceProvider from DI, set a JobFactory that uses it
                if (_serviceProvider != null)
                {
                    var jobFactory = new Blazor.Quartz.Core.Dependency.ServiceProviderJobFactory(_serviceProvider);
                    scheduler.JobFactory = jobFactory;
                }
            }
        }

        /// <summary>
        /// Ensure scheduler initialized
        /// </summary>
        private async Task EnsureSchedulerAsync()
        {
            if (scheduler == null)
            {
                await InitSchedulerAsync();
            }
        }

        /// <summary>
        /// 开启调度器
        /// </summary>
        /// <returns></returns>
        public async Task<bool> StartScheduleAsync()
        {
            //初始化数据库表结构
            await InitDBTableAsync();
            //初始化Scheduler
            await InitSchedulerAsync();
            //开启调度器
            if (scheduler.InStandbyMode)
            {
                await scheduler.Start();
                Log.Information("任务调度启动！");
            }
            return scheduler.InStandbyMode;
        }

        /// <summary>
        /// 宿主退出时永久关闭调度器，并等待正在执行的任务结束。
        /// </summary>
        public async Task ShutdownScheduleAsync()
        {
            if (scheduler == null || scheduler.IsShutdown)
            {
                return;
            }

            Log.Information("任务调度正在关闭，等待正在执行的任务结束！");
            await scheduler.Shutdown(waitForJobsToComplete: true);
            Log.Information("任务调度已关闭！");
        }

        /// <summary>
        /// 添加一个工作调度
        /// </summary>
        /// <param name="entity"></param>
        /// <param name="actionType">0:新增 1:修改</param>
        /// <param name="runNumber"></param>
        /// <returns></returns>
        public async Task<BaseResult> AddScheduleJobAsync(ScheduleEntity entity,int actionType, long? runNumber = null)
        {
            await EnsureSchedulerAsync();
            var result = new BaseResult();
            try
            {
                //检查任务是否已存在
                var jobKey = new JobKey(entity.JobName, entity.JobGroup);
                bool isRestart = false;
                //操作类型为0是验证任务是否存在
                if (actionType == 0)
                {
                    if (await scheduler.CheckExists(jobKey))
                    {
                        result.Code = 500;
                        result.Msg = "任务已存在";
                        return result;
                    }
                    isRestart = false;
                }
                else 
                {
                    var appInfo = await GetJobBriefInfoAsync(jobKey);
                    if (appInfo.TriggerState == TriggerState.Normal || appInfo.TriggerState == TriggerState.Blocked) 
                    {
                        //需要重启
                        isRestart = true;
                    }
                    runNumber = await GetRunNumberAsync(jobKey);
                    await StopOrDelScheduleJobAsync(entity.JobGroup, entity.JobName, true, true);
                }
                
                //http请求配置
                var httpDir = new Dictionary<string, string>()
                {
                    { QuartzConstant.EndAt, entity.EndTime.ToString()},
                    { QuartzConstant.JobTypeEnum, ((int)entity.JobType).ToString()},
                };
                if (runNumber.HasValue)
                    httpDir.Add(QuartzConstant.RUNNUMBER, runNumber.ToString());

                IJobConfigurator jobConfigurator = null;
                if (entity.JobType == JobTypeEnum.Url)
                {
                    jobConfigurator = JobBuilder.Create<HttpJob>();
                    httpDir.Add(QuartzConstant.REQUESTURL, entity.RequestUrl);
                    httpDir.Add(QuartzConstant.HEADERS, entity.Headers);
                    httpDir.Add(QuartzConstant.REQUESTPARAMETERS, entity.RequestParameters);
                    httpDir.Add(QuartzConstant.REQUESTTYPE, ((int)entity.RequestType).ToString());
                    httpDir.Add(QuartzConstant.TIMEOUT, entity.TimeOut.ToString());
                    httpDir.Add(QuartzConstant.CovenantReturnModel, entity.CovenantReturnModel.ToString());
                }

                // 定义这个工作，并将其绑定到我们的IJob实现类                
                IJobDetail job = jobConfigurator
                    .SetJobData(new JobDataMap(httpDir))
                    .WithDescription(entity.Description)
                    .WithIdentity(entity.JobName, entity.JobGroup)
                    .Build();
                // 创建触发器
                ITrigger trigger;
                //校验是否正确的执行周期表达式
                if (entity.TriggerType == TriggerTypeEnum.Cron)//CronExpression.IsValidExpression(entity.Cron))
                {
                    trigger = CreateCronTrigger(entity);
                }
                else
                {
                    trigger = CreateSimpleTrigger(entity);
                }

                // 告诉Quartz使用我们的触发器来安排作业
                await scheduler.ScheduleJob(job, trigger);

                //任务需要暂停
                if (!isRestart) 
                {
                    await scheduler.PauseJob(jobKey);
                }

                result.Code = 200;

                if (actionType == 0) 
                {
                    await DingTalkRobot.SendTextMessage($"【通知】新增任务 {entity.JobGroup}-{entity.JobName}", null, false);
                }
            }
            catch (Exception ex)
            {
                result.Code = 505;
                result.Msg = ex.Message;
            }
            return result;
        }

        /// <summary>
        /// 暂停/删除 指定的计划
        /// </summary>
        /// <param name="jobGroup">任务分组</param>
        /// <param name="jobName">任务名称</param>
        /// <param name="isDelete">停止并删除任务</param>
        /// <param name="isEdit">是否为编辑</param>
        /// <returns></returns>
        public async Task<BaseResult> StopOrDelScheduleJobAsync(string jobGroup, string jobName, bool isDelete = false, bool isEdit = false)
        {
            await EnsureSchedulerAsync();
            BaseResult result;
            try
            {
                var jobKey = new JobKey(jobName, jobGroup);
                await scheduler.PauseJob(jobKey);
                await scheduler.Interrupt(jobKey);

                if (isDelete)
                {
                    await scheduler.DeleteJob(jobKey);
                    result = new BaseResult
                    {
                        Code = 200,
                        Msg = "删除任务计划成功！"
                    };

                    //删除日志
                    if (!isEdit)
                    {
                        await DbContext.ExecuteAsync($"DELETE FROM {QuartzConstant.TablePrefix}JOB_EXECUTION_LOG WHERE JOB_GROUP=@JOB_GROUP AND JOB_NAME=@JOB_NAME", new { JOB_GROUP = jobGroup, JOB_NAME = jobName });
                        await DingTalkRobot.SendTextMessage($"【通知】{jobGroup}-{jobName} 已删除", null, false);
                    }
                }
                else
                {
                    result = new BaseResult
                    {
                        Code = 200,
                        Msg = "停止任务计划成功！"
                    };
                    await DingTalkRobot.SendTextMessage($"【通知】{jobGroup}-{jobName} 已暂停", null, false);
                }

            }
            catch (Exception ex)
            {
                result = new BaseResult
                {
                    Code = 505,
                    Msg = "停止任务计划失败" + ex.Message
                };
            }
            return result;
        }

        /// <summary>
        /// 恢复运行暂停的任务
        /// </summary>
        /// <param name="jobName">任务名称</param>
        /// <param name="jobGroup">任务分组</param>
        public async Task<BaseResult> ResumeJobAsync(string jobGroup, string jobName)
        {
            await EnsureSchedulerAsync();
            BaseResult result = new BaseResult();
            try
            {
                if (DbContext.Exists($"SELECT COUNT(1) FROM {QuartzConstant.TablePrefix}JOB_GROUP WHERE JOB_GROUP_NAME=@JOB_GROUP_NAME AND IS_ENABLE=0", new { JOB_GROUP_NAME = jobGroup })) 
                {
                    result.Code = 500;
                    result.Msg = "恢复任务计划失败,原因:所属应用已停用";
                    return result;
                }

                //检查任务是否存在
                var jobKey = new JobKey(jobName, jobGroup);
                if (await scheduler.CheckExists(jobKey))
                {
                    var jobDetail = await scheduler.GetJobDetail(jobKey);
                    var endTime = jobDetail.JobDataMap.GetString("EndAt");
                    if (!string.IsNullOrWhiteSpace(endTime) && DateTime.Parse(endTime) <= DateTime.Now)
                    {
                        result.Code = 500;
                        result.Msg = "恢复任务计划失败,原因:Job的结束时间已过期";
                    }
                    else
                    {
                        //任务已经存在则暂停任务
                        await scheduler.ResumeJob(jobKey);
                        result.Msg = "恢复任务计划成功！";
                        Log.Information(string.Format("任务“{0}”恢复运行", jobName));
                        await DingTalkRobot.SendTextMessage($"【通知】{jobGroup}-{jobName} 已恢复运行", null, false);
                    }
                }
                else
                {
                    result.Code = 500;
                    result.Msg = "任务不存在";
                }
            }
            catch (Exception ex)
            {
                result.Msg = "恢复任务计划失败！";
                result.Code = 500;
                Log.Error(string.Format("恢复任务失败！{0}", ex));
            }
            return result;
        }

        /// <summary>
        /// 查询任务
        /// </summary>
        /// <param name="jobGroup"></param>
        /// <param name="jobName"></param>
        /// <returns></returns>
        public async Task<ScheduleEntity> QueryJobAsync(string jobGroup, string jobName)
        {
            await EnsureSchedulerAsync();
            var entity = new ScheduleEntity();
            var jobKey = new JobKey(jobName, jobGroup);
            var jobDetail = await scheduler.GetJobDetail(jobKey);
            var triggersList = await scheduler.GetTriggersOfJob(jobKey);
            var triggers = triggersList.AsEnumerable().FirstOrDefault();
            var intervalSeconds = (triggers as SimpleTriggerImpl)?.RepeatInterval.TotalSeconds;
            var endTime = jobDetail.JobDataMap.GetString("EndAt");
            entity.BeginTime = triggers.StartTimeUtc.LocalDateTime;
            if (!string.IsNullOrWhiteSpace(endTime)) entity.EndTime = DateTime.Parse(endTime);
            if (intervalSeconds.HasValue) entity.IntervalSecond = Convert.ToInt32(intervalSeconds.Value);
            entity.JobGroup = jobGroup;
            entity.JobName = jobName;
            var TimeOut = jobDetail.JobDataMap.GetString(QuartzConstant.TIMEOUT);
            if (!string.IsNullOrEmpty(TimeOut)) 
            {
                entity.TimeOut = Convert.ToInt32(TimeOut);
            }
            var CovenantReturnModel= jobDetail.JobDataMap.GetString(QuartzConstant.CovenantReturnModel);
            if (!string.IsNullOrEmpty(CovenantReturnModel))
            {
                entity.CovenantReturnModel = Convert.ToBoolean(CovenantReturnModel);
            }
            entity.Cron = (triggers as CronTriggerImpl)?.CronExpressionString;
            entity.RunTimes = (triggers as SimpleTriggerImpl)?.RepeatCount;
            entity.TriggerType = triggers is SimpleTriggerImpl ? TriggerTypeEnum.Simple : TriggerTypeEnum.Cron;
            entity.Description = jobDetail.Description;
            //旧代码没有保存JobTypeEnum，所以None可以默认为Url。
            entity.JobType = (JobTypeEnum)int.Parse(jobDetail.JobDataMap.GetString(QuartzConstant.JobTypeEnum) ?? "1");

            switch (entity.JobType)
            {
                case JobTypeEnum.None:
                    break;
                case JobTypeEnum.Url:
                    entity.RequestUrl = jobDetail.JobDataMap.GetString(QuartzConstant.REQUESTURL);
                    entity.RequestType = (RequestTypeEnum)int.Parse(jobDetail.JobDataMap.GetString(QuartzConstant.REQUESTTYPE));
                    entity.RequestParameters = jobDetail.JobDataMap.GetString(QuartzConstant.REQUESTPARAMETERS);
                    entity.Headers = jobDetail.JobDataMap.GetString(QuartzConstant.HEADERS);
                    break;
                default:
                    break;
            }
            return entity;
        }

        /// <summary>
        /// 立即执行
        /// </summary>
        /// <param name="jobKey"></param>
        /// <returns></returns>
        public async Task<bool> TriggerJobAsync(JobKey jobKey)
        {
            await EnsureSchedulerAsync();
            await scheduler.TriggerJob(jobKey);
            return true;
        }

        /// <summary>
        /// 立即执行
        /// </summary>
        /// <param name="jobKey"></param>
        /// <returns></returns>
        public async Task<bool> ExecuteNow(string jobGroup, string jobName)
        {
            await EnsureSchedulerAsync();
            var jobKey = new JobKey(jobName, jobGroup);
            await scheduler.TriggerJob(jobKey);
            return true;
        }

        /// <summary>
        /// 获取运行次数
        /// </summary>
        /// <param name="jobKey"></param>
        /// <returns></returns>
        public async Task<long> GetRunNumberAsync(JobKey jobKey)
        {
            await EnsureSchedulerAsync();
            var jobDetail = await scheduler.GetJobDetail(jobKey);
            return jobDetail.JobDataMap.GetLong(QuartzConstant.RUNNUMBER);
        }

        /// <summary>
        /// 获取所有Job（详情信息 - 初始化页面调用）
        /// </summary>
        /// <returns></returns>
        public async Task<List<JobInfoEntity>> GetAllJobAsync()
        {
            await EnsureSchedulerAsync();
            List<JobKey> jboKeyList = new List<JobKey>();
            List<JobInfoEntity> jobInfoList = new List<JobInfoEntity>();
            var groupNames = await scheduler.GetJobGroupNames();
            foreach (var groupName in groupNames.OrderBy(t => t))
            {
                jboKeyList.AddRange(await scheduler.GetJobKeys(GroupMatcher<JobKey>.GroupEquals(groupName)));
                jobInfoList.Add(new JobInfoEntity() { GroupName = groupName });
            }
            foreach (var jobKey in jboKeyList.OrderBy(t => t.Name))
            {
                var jobDetail = await scheduler.GetJobDetail(jobKey);
                var triggersList = await scheduler.GetTriggersOfJob(jobKey);
                var triggers = triggersList.AsEnumerable().FirstOrDefault();

                var interval = string.Empty;
                if (triggers is SimpleTriggerImpl)
                    interval = (triggers as SimpleTriggerImpl)?.RepeatInterval.ToString();
                else
                    interval = (triggers as CronTriggerImpl)?.CronExpressionString;

                foreach (var jobInfo in jobInfoList)
                {
                    if (jobInfo.GroupName == jobKey.Group)
                    {
                        //旧代码没有保存JobTypeEnum，所以None可以默认为Url。
                        var jobType = (JobTypeEnum)jobDetail.JobDataMap.GetLong(QuartzConstant.JobTypeEnum);
                        jobType = jobType == JobTypeEnum.None ? JobTypeEnum.Url : jobType;

                        var triggerAddress = string.Empty;
                        if (jobType == JobTypeEnum.Url)
                            triggerAddress = jobDetail.JobDataMap.GetString(QuartzConstant.REQUESTURL);

                        jobInfo.JobInfoList.Add(new JobInfo()
                        {
                            Name = jobKey.Name,
                            LastErrMsg = jobDetail.JobDataMap.GetString(QuartzConstant.EXCEPTION),
                            TriggerAddress = triggerAddress,
                            TriggerState = await scheduler.GetTriggerState(triggers.Key),
                            PreviousFireTime = triggers.GetPreviousFireTimeUtc()?.LocalDateTime,
                            NextFireTime = triggers.GetNextFireTimeUtc()?.LocalDateTime,
                            BeginTime = triggers.StartTimeUtc.LocalDateTime,
                            Interval = interval,
                            EndTime = triggers.EndTimeUtc?.LocalDateTime,
                            Description = jobDetail.Description,
                            RequestType = jobDetail.JobDataMap.GetString(QuartzConstant.REQUESTTYPE),
                            RunNumber = jobDetail.JobDataMap.GetLong(QuartzConstant.RUNNUMBER),
                            JobType = (long)jobType
                            //(triggers as SimpleTriggerImpl)?.TimesTriggered
                            //CronTriggerImpl 中没有 TimesTriggered 所以自己RUNNUMBER记录
                        });
                        continue;
                    }
                }
            }
            return jobInfoList;
        }

        /// <summary>
        /// 移除异常信息
        /// 因为只能在IJob持久化操作JobDataMap，所有这里直接暴力操作数据库。
        /// </summary>
        /// <param name="jobGroup"></param>
        /// <param name="jobName"></param>
        /// <returns></returns>          
        public async Task<bool> RemoveErrLog(string jobGroup, string jobName)
        {
            await EnsureSchedulerAsync();
            IRepositorie logRepositorie = RepositorieFactory.CreateRepositorie(driverDelegateType, dbProvider);

            if (logRepositorie == null) return false;

            await logRepositorie.RemoveErrLogAsync(jobGroup, jobName);

            var jobKey = new JobKey(jobName, jobGroup);
            var jobDetail = await scheduler.GetJobDetail(jobKey);
            jobDetail.JobDataMap[QuartzConstant.EXCEPTION] = string.Empty;

            return true;
        }

        /// <summary>
        /// 获取所有Job信息（简要信息 - 刷新数据的时候使用）
        /// </summary>
        /// <returns></returns>
        public async Task<List<JobBriefInfoEntity>> GetAllJobBriefInfoAsync()
        {
            await EnsureSchedulerAsync();
            List<JobKey> jboKeyList = new List<JobKey>();
            List<JobBriefInfoEntity> jobInfoList = new List<JobBriefInfoEntity>();
            var groupNames = await scheduler.GetJobGroupNames();
            foreach (var groupName in groupNames.OrderBy(t => t))
            {
                jboKeyList.AddRange(await scheduler.GetJobKeys(GroupMatcher<JobKey>.GroupEquals(groupName)));
                jobInfoList.Add(new JobBriefInfoEntity() { GroupName = groupName });
            }
            foreach (var jobKey in jboKeyList.OrderBy(t => t.Name))
            {
                var jobDetail = await scheduler.GetJobDetail(jobKey);
                var triggersList = await scheduler.GetTriggersOfJob(jobKey);
                var triggers = triggersList.AsEnumerable().FirstOrDefault();

                foreach (var jobInfo in jobInfoList)
                {
                    if (jobInfo.GroupName == jobKey.Group)
                    {
                        jobInfo.JobInfoList.Add(new JobBriefInfo()
                        {
                            Name = jobKey.Name,
                            LastErrMsg = jobDetail.JobDataMap.GetString(QuartzConstant.EXCEPTION),
                            TriggerState = await scheduler.GetTriggerState(triggers.Key),
                            PreviousFireTime = triggers.GetPreviousFireTimeUtc()?.LocalDateTime,
                            NextFireTime = triggers.GetNextFireTimeUtc()?.LocalDateTime,
                            ErrorExecutions = jobDetail.JobDataMap.GetLong(QuartzConstant.RUNNUMBER)
                        });
                        continue;
                    }
                }
            }
            return jobInfoList;
        }

        /// <summary>
        /// 获取所有Job信息
        /// </summary>
        /// <returns></returns>
        public async Task<List<JobBriefInfo>> GetAllJobBriefInfoAsync_New()
        {
            await EnsureSchedulerAsync();
            List<JobKey> jboKeyList = new List<JobKey>();
            List<JobBriefInfoEntity> jobInfoList = new List<JobBriefInfoEntity>();
            List<JobBriefInfo> jobList = new List<JobBriefInfo>();
            var groupNames = await scheduler.GetJobGroupNames();
            foreach (var groupName in groupNames.OrderBy(t => t))
            {
                jboKeyList.AddRange(await scheduler.GetJobKeys(GroupMatcher<JobKey>.GroupEquals(groupName)));
                jobInfoList.Add(new JobBriefInfoEntity() { GroupName = groupName });
            }
            foreach (var jobKey in jboKeyList.OrderBy(t => t.Name))
            {
                var jobDetail = await scheduler.GetJobDetail(jobKey);
                var triggersList = await scheduler.GetTriggersOfJob(jobKey);
                var triggers = triggersList.AsEnumerable().FirstOrDefault();

                foreach (var jobInfo in jobInfoList)
                {
                    if (jobInfo.GroupName == jobKey.Group)
                    {
                        jobList.Add(new JobBriefInfo()
                        {
                            Name = jobKey.Name,
                            GroupName = jobKey.Group,
                            TriggerState = await scheduler.GetTriggerState(triggers.Key),
                            PreviousFireTime = triggers.GetPreviousFireTimeUtc()?.LocalDateTime,
                            NextFireTime = triggers.GetNextFireTimeUtc()?.LocalDateTime,
                            ErrorExecutions = jobDetail.JobDataMap.GetLong(QuartzConstant.RUNNUMBER)
                        });
                        continue;
                    }
                }
            }
            return jobList;
        }

        /// <summary>
        /// 获取Job信息
        /// </summary>
        /// <param name="jobKey"></param>
        /// <returns></returns>
        public async Task<JobBriefInfo> GetJobBriefInfoAsync(JobKey jobKey) 
        {
            await EnsureSchedulerAsync();
            JobBriefInfo jobInfo = new JobBriefInfo();
            var jobDetail = await scheduler.GetJobDetail(jobKey);
            var triggersList = await scheduler.GetTriggersOfJob(jobKey);
            var triggers = triggersList.AsEnumerable().FirstOrDefault();

            jobInfo = new JobBriefInfo()
            {
                Name = jobKey.Name,
                GroupName = jobKey.Group,
                LastErrMsg = jobDetail.JobDataMap.GetString(QuartzConstant.EXCEPTION),
                TriggerState = await scheduler.GetTriggerState(triggers.Key),
                PreviousFireTime = triggers.GetPreviousFireTimeUtc()?.LocalDateTime,
                NextFireTime = triggers.GetNextFireTimeUtc()?.LocalDateTime,
                ErrorExecutions = jobDetail.JobDataMap.GetLong(QuartzConstant.RUNNUMBER)
            };

            return jobInfo;
        }

        /// <summary>
        /// 停止任务调度
        /// </summary>
        public async Task<bool> StopScheduleAsync()
        {
            //判断调度是否已经关闭
            if (!scheduler.InStandbyMode)
            {
                //等待任务运行完成
                await scheduler.Standby(); //TODO  注意：Shutdown后Start会报错，所以这里使用暂停。
                Log.Information("任务调度暂停！");
            }
            return !scheduler.InStandbyMode;
        }

        /// <summary>
        /// 创建类型Simple的触发器
        /// </summary>
        /// <param name="entity"></param>
        /// <returns></returns>
        private ITrigger CreateSimpleTrigger(ScheduleEntity entity)
        {
            //作业触发器
            if (entity.RunTimes.HasValue && entity.RunTimes > 0)
            {
                return TriggerBuilder.Create()
               .WithIdentity(entity.JobName, entity.JobGroup)
               .StartAt(entity.BeginTime)//开始时间
                                         //.EndAt(entity.EndTime)//结束时间
               .WithSimpleSchedule(x =>
               {
                   x.WithIntervalInSeconds(entity.IntervalSecond.Value)//执行时间间隔，单位秒
                        .WithRepeatCount(entity.RunTimes.Value)//执行次数、默认从0开始
                        .WithMisfireHandlingInstructionFireNow();
               })
               .ForJob(entity.JobName, entity.JobGroup)//作业名称
               .Build();
            }
            else
            {
                return TriggerBuilder.Create()
               .WithIdentity(entity.JobName, entity.JobGroup)
               .StartAt(entity.BeginTime)//开始时间
                                         //.EndAt(entity.EndTime)//结束时间
               .WithSimpleSchedule(x =>
               {
                   x.WithIntervalInSeconds(entity.IntervalSecond.Value)//执行时间间隔，单位秒
                        .RepeatForever()//无限循环
                        .WithMisfireHandlingInstructionFireNow();
               })
               .ForJob(entity.JobName, entity.JobGroup)//作业名称
               .Build();
            }

        }

        /// <summary>
        /// 创建类型Cron的触发器
        /// </summary>
        /// <param name="entity"></param>
        /// <returns></returns>
        private ITrigger CreateCronTrigger(ScheduleEntity entity)
        {
            // 作业触发器
            return TriggerBuilder.Create()

                   .WithIdentity(entity.JobName, entity.JobGroup)
                   .StartAt(entity.BeginTime)//开始时间
                                             //.EndAt(entity.EndTime)//结束时间
                   .WithCronSchedule(entity.Cron, cronScheduleBuilder => cronScheduleBuilder
                       .InTimeZone(AppConfig.CronTimeZone)
                       .WithMisfireHandlingInstructionFireAndProceed())//指定cron表达式
                   .ForJob(entity.JobName, entity.JobGroup)//作业名称
                   .Build();
        }

        /// <summary>
        /// 获取Job运行状态（近12小时内无执行数据的小时返回0，保证看板折线图数据连贯）
        /// </summary>
        /// <returns></returns>
        public async Task<IEnumerable<JobRunningState>> GetJobRunningState()
        {
            var allRunningStatus = await DbContext.QueryAsync<JobRunningState>("WITH Hours AS (SELECT DISTINCT DATEPART(HOUR, DATEADD(HOUR, -number, GETDATE())) AS HourOfDay FROM master.dbo.spt_values WHERE type = 'P' AND number BETWEEN 0 AND 12)SELECT  h.HourOfDay,COUNT(j.ID) AS [Count],  COUNT(CASE WHEN j.EXECUTION_STATUS = 0 THEN 1 END) AS CountStatus0, COUNT(CASE WHEN j.EXECUTION_STATUS = 1 THEN 1 END) AS CountStatus1 FROM Hours h LEFT JOIN QRTZ_JOB_EXECUTION_LOG j ON DATEPART(HOUR, j.BEGIN_TIME) = h.HourOfDay AND j.BEGIN_TIME >= DATEADD(HOUR, -12, GETDATE()) GROUP BY    h.HourOfDay ORDER BY    h.HourOfDay");
            return allRunningStatus;
        }
    }
}

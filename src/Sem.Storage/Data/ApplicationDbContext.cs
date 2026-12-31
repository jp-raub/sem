using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Sem.Web.Runtime;
using Sem.Web.Core;
namespace Sem.Web.Data;
public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<NotificationScheduleState> NotificationScheduleStates => Set<NotificationScheduleState>();
    public DbSet<NotificationReservation> NotificationReservations => Set<NotificationReservation>();
    public DbSet<SiteState> SiteStates => Set<SiteState>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<InvitationRequest> InvitationRequests => Set<InvitationRequest>();
    public DbSet<EmailTicket> EmailTickets => Set<EmailTicket>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<DailyDigestRun> DailyDigestRuns => Set<DailyDigestRun>();
    public DbSet<DailyDigestMail> DailyDigestMails => Set<DailyDigestMail>();
    public DbSet<BusinessNotification> BusinessNotifications => Set<BusinessNotification>();
    public DbSet<Delivery> Deliveries => Set<Delivery>();
    public DbSet<PushDevice> PushDevices => Set<PushDevice>();
    public DbSet<TestEvent> Events => Set<TestEvent>();
    public DbSet<Participation> Participations => Set<Participation>();
    public DbSet<Audit> Audits => Set<Audit>();
    public DbSet<PasskeyAddition> PasskeyAdditions => Set<PasskeyAddition>();
    public DbSet<EmailChangeOperation> EmailChangeOperations => Set<EmailChangeOperation>();
    public DbSet<EmailChangeRateState> EmailChangeRateStates => Set<EmailChangeRateState>();
    public DbSet<EmailChangeMail> EmailChangeMails => Set<EmailChangeMail>();
    public DbSet<PasskeyRecoveryOperation> PasskeyRecoveryOperations => Set<PasskeyRecoveryOperation>();
    public DbSet<PasskeyRecoveryAdminChallenge> PasskeyRecoveryAdminChallenges => Set<PasskeyRecoveryAdminChallenge>();
    public DbSet<PasskeyRecoveryRateState> PasskeyRecoveryRateStates => Set<PasskeyRecoveryRateState>();
    public DbSet<PasskeyRecoveryMail> PasskeyRecoveryMails => Set<PasskeyRecoveryMail>();
    public DbSet<PasskeyRecoveryAudit> PasskeyRecoveryAudits => Set<PasskeyRecoveryAudit>();
    public DbSet<PasskeyDeletionProof> PasskeyDeletionProofs => Set<PasskeyDeletionProof>();
    public DbSet<RevokedAuthSession> RevokedAuthSessions => Set<RevokedAuthSession>();
    public DbSet<ServiceSettings> ServiceSettings => Set<ServiceSettings>();
    public DbSet<UserNotificationPreference> UserNotificationPreferences => Set<UserNotificationPreference>();
    public DbSet<UserEventNotificationDefault> UserEventNotificationDefaults => Set<UserEventNotificationDefault>();
    public DbSet<UserLastLogin> UserLastLogins => Set<UserLastLogin>();
    public DbSet<UserServiceNoticeOptOut> UserServiceNoticeOptOuts => Set<UserServiceNoticeOptOut>();
    public DbSet<UserNotificationKindSetting> UserNotificationKindSettings => Set<UserNotificationKindSetting>();
    public DbSet<AccountDevice> AccountDevices => Set<AccountDevice>();
    public DbSet<AccountDeletionRequest> AccountDeletionRequests => Set<AccountDeletionRequest>();
    public DbSet<DeletedAccount> DeletedAccounts => Set<DeletedAccount>();
    public DbSet<AccountRecoveryRequest> AccountRecoveryRequests => Set<AccountRecoveryRequest>();
    public DbSet<SelfReleaseRequest> SelfReleaseRequests => Set<SelfReleaseRequest>();
    public DbSet<PartExceptionRequest> PartExceptionRequests => Set<PartExceptionRequest>();
    public DbSet<ApprovalRecord> ApprovalRecords => Set<ApprovalRecord>();
    public DbSet<AdminNotificationPreference> AdminNotificationPreferences => Set<AdminNotificationPreference>();
    public DbSet<AdminNotificationDelivery> AdminNotificationDeliveries => Set<AdminNotificationDelivery>();
    public DbSet<NoticeDelivery> NoticeDeliveries => Set<NoticeDelivery>();
    public DbSet<AccountDeletionMail> AccountDeletionMails => Set<AccountDeletionMail>();
    public DbSet<EventNotificationSetting> EventNotificationSettings => Set<EventNotificationSetting>();
    public DbSet<BackupSchedule> BackupSchedules => Set<BackupSchedule>();
    public DbSet<MailTemplate> MailTemplates => Set<MailTemplate>();
    public DbSet<MailTemplateSettings> MailTemplateSettings => Set<MailTemplateSettings>();
    public DbSet<MailSettingsRevision> MailSettingsRevisions => Set<MailSettingsRevision>();
    public DbSet<MailSettingsState> MailSettingsStates => Set<MailSettingsState>();
    public DbSet<UserProfile> UserProfiles => Set<UserProfile>();
    public DbSet<EventHeaderImage> EventHeaderImages => Set<EventHeaderImage>();
    public DbSet<ProfileImage> ProfileImages => Set<ProfileImage>();
    public DbSet<ProfileQuestion> ProfileQuestions => Set<ProfileQuestion>();
    public DbSet<ProfileAnswer> ProfileAnswers => Set<ProfileAnswer>();
    public DbSet<ProfileQrCredential> ProfileQrCredentials => Set<ProfileQrCredential>();
    public DbSet<SessionEvent> SessionEvents => Set<SessionEvent>();
    public DbSet<EventAdmin> EventAdmins => Set<EventAdmin>();
    public DbSet<EventPhase> Phases => Set<EventPhase>();
    public DbSet<PartPresetState> PartPresetStates => Set<PartPresetState>();
    public DbSet<PartPreset> PartPresets => Set<PartPreset>();
    public DbSet<EventPresetSection> EventPresetSections => Set<EventPresetSection>();
    public DbSet<EventPartDefinition> EventPartDefinitions => Set<EventPartDefinition>();
    public DbSet<EventParticipantQr> EventParticipantQrs => Set<EventParticipantQr>();
    public DbSet<EventQrRead> EventQrReads => Set<EventQrRead>();
    public DbSet<EventQrOperation> EventQrOperations => Set<EventQrOperation>();
    public DbSet<EventReceptionState> EventReceptionStates => Set<EventReceptionState>();
    public DbSet<EventReception> EventReceptions => Set<EventReception>();
    public DbSet<ReceptionOperation> ReceptionOperations => Set<ReceptionOperation>();
    public DbSet<EventComment> EventComments => Set<EventComment>();
    public DbSet<CommentOperation> CommentOperations => Set<CommentOperation>();
    public DbSet<EventQuestion> EventQuestions => Set<EventQuestion>();
    public DbSet<EventCheckinItem> EventCheckinItems => Set<EventCheckinItem>();
    public DbSet<CheckinItemPreset> CheckinItemPresets => Set<CheckinItemPreset>();
    public DbSet<EventCheckinConfirmation> EventCheckinConfirmations => Set<EventCheckinConfirmation>();
    public DbSet<EventQuestionAnswer> EventQuestionAnswers => Set<EventQuestionAnswer>();
    public DbSet<NoticeQuestionSet> NoticeQuestionSets => Set<NoticeQuestionSet>();
    public DbSet<NoticeQuestion> NoticeQuestions => Set<NoticeQuestion>();
    public DbSet<NoticeOperationQuestion> NoticeOperationQuestions => Set<NoticeOperationQuestion>();
    public DbSet<NoticeAnswer> NoticeAnswers => Set<NoticeAnswer>();
    public DbSet<EventParticipantState> EventParticipantStates => Set<EventParticipantState>();
    public DbSet<EventSpectator> EventSpectators => Set<EventSpectator>();
    public DbSet<EventSpectatorWait> EventSpectatorWaits => Set<EventSpectatorWait>();
    public DbSet<EventSlotLock> EventSlotLocks => Set<EventSlotLock>();
    public DbSet<EventChangeNotice> EventChangeNotices => Set<EventChangeNotice>();
    public DbSet<EventPhaseNotice> EventPhaseNotices => Set<EventPhaseNotice>();
    public DbSet<RegistrationMailItem> RegistrationMailItems => Set<RegistrationMailItem>();
    public DbSet<RegistrationOperation> RegistrationOperations => Set<RegistrationOperation>();
    public DbSet<EventRollbackOperation> EventRollbackOperations => Set<EventRollbackOperation>();
    public DbSet<EventRollbackAffectedUser> EventRollbackAffectedUsers => Set<EventRollbackAffectedUser>();
    public DbSet<EventRollbackMail> EventRollbackMails => Set<EventRollbackMail>();
    public DbSet<ManualNotificationMailAdmission> ManualNotificationMailAdmissions => Set<ManualNotificationMailAdmission>();
    public DbSet<ManualNotificationMailDelivery> ManualNotificationMailDeliveries => Set<ManualNotificationMailDelivery>();
    public DbSet<EventProgressState> EventProgressStates => Set<EventProgressState>();
    public DbSet<ProgressMark> ProgressMarks => Set<ProgressMark>();
    public DbSet<ProgressEstimate> ProgressEstimates => Set<ProgressEstimate>();
    public DbSet<ProgressOperation> ProgressOperations => Set<ProgressOperation>();
    public DbSet<EventShorteningPolicy> EventShorteningPolicies => Set<EventShorteningPolicy>();
    public DbSet<ShorteningOperation> ShorteningOperations => Set<ShorteningOperation>();
    public DbSet<TimePart> TimeParts => Set<TimePart>();
    public DbSet<Song> Songs => Set<Song>();
    public DbSet<SongPart> SongParts => Set<SongPart>();
    public DbSet<ThemeCatalogEntry> ThemeCatalogEntries => Set<ThemeCatalogEntry>();
    public DbSet<UserThemePreference> UserThemePreferences => Set<UserThemePreference>();
    public DbSet<EventThemePreference> EventThemePreferences => Set<EventThemePreference>();
    public DbSet<SiteThemePreference> SiteThemePreferences => Set<SiteThemePreference>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<EmailChangeOperation>().HasIndex(x => x.UserId).IsUnique();
        b.Entity<EmailChangeOperation>().HasIndex(x => x.TargetEmailHash).IsUnique();
        b.Entity<EmailChangeOperation>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<EmailChangeOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EmailChangeOperation>().ToTable("EmailChangeOperations", t => {
            t.HasCheckConstraint("CK_EmailChangeOperation_State", "\"Status\" IN ('Pending','Completed','Cancelled','Invalidated') AND \"RowVersion\">0");
            t.HasCheckConstraint("CK_EmailChangeOperation_Hashes", "length(\"OriginalEmailHash\")=64 AND length(\"SessionHash\")=64 AND (\"TargetEmailHash\" IS NULL OR length(\"TargetEmailHash\")=64) AND (\"TokenHash\" IS NULL OR length(\"TokenHash\")=64)");
        });
        b.Entity<EmailChangeRateState>().HasKey(x => x.UserId);
        b.Entity<EmailChangeRateState>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<EmailChangeRateState>().HasOne<ApplicationUser>().WithOne().HasForeignKey<EmailChangeRateState>(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EmailChangeRateState>().ToTable("EmailChangeRateStates", t => t.HasCheckConstraint("CK_EmailChangeRateState_Version", "\"RowVersion\">0"));
        b.Entity<EmailChangeMail>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EmailChangeMail>().HasIndex(x => new { x.Status, x.Due });
        b.Entity<EmailChangeMail>().ToTable("EmailChangeMails", t => {
            t.HasCheckConstraint("CK_EmailChangeMail_Kind", "\"Kind\" IN ('Verification','OldAddressNotice')");
            t.HasCheckConstraint("CK_EmailChangeMail_State", "\"Status\" IN ('Pending','Sending','Sent','Failed','Cancelled') AND \"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_EmailChangeMail_Claim", "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
        });
        b.Entity<PasskeyRecoveryOperation>().HasIndex(x => x.UserId).IsUnique();
        b.Entity<PasskeyRecoveryOperation>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<PasskeyRecoveryOperation>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryOperation>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.AdminId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryOperation>().ToTable("PasskeyRecoveryOperations", t => {
            t.HasCheckConstraint("CK_PasskeyRecoveryOperation_State",
                "\"Status\" IN ('Pending','HostPrepared','EmailConfirmed','Completed','Expired','Cancelled','Invalidated') AND \"RowVersion\">0");
            t.HasCheckConstraint("CK_PasskeyRecoveryOperation_Hashes",
                "length(\"EmailHash\")=64 AND length(\"SecurityStamp\")>0 AND (\"TokenHash\" IS NULL OR length(\"TokenHash\")=64) AND (\"GrantHash\" IS NULL OR length(\"GrantHash\")=64) AND (\"CreationChallengeHash\" IS NULL OR length(\"CreationChallengeHash\")=64)");
            t.HasCheckConstraint("CK_PasskeyRecoveryOperation_Reason", "length(trim(\"Reason\")) BETWEEN 3 AND 500");
            t.HasCheckConstraint("CK_PasskeyRecoveryOperation_Actor",
                "((\"RecoveryMode\"='Administrator' AND \"ActorType\"='Administrator' AND \"AdminId\" IS NOT NULL AND \"ActorId\"=\"AdminId\" AND \"BackupId\" IS NULL) OR (\"RecoveryMode\"='HostEmergency' AND \"ActorType\"='HostOperator' AND \"AdminId\" IS NULL AND length(trim(\"ActorId\")) BETWEEN 1 AND 128 AND \"BackupId\" IS NOT NULL AND length(\"BackupId\")=64))");
        });
        b.Entity<PasskeyRecoveryAdminChallenge>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.AdminId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryAdminChallenge>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryAdminChallenge>().HasIndex(x =>
            new { x.AdminId, x.TargetUserId, x.SessionHash, x.ExpiresAt });
        b.Entity<PasskeyRecoveryAdminChallenge>().ToTable("PasskeyRecoveryAdminChallenges", t => {
            t.HasCheckConstraint("CK_PasskeyRecoveryAdminChallenge_Hashes",
                "length(\"SessionHash\")=64 AND length(\"ContextHash\")=64 AND length(\"ChallengeHash\")=64");
            t.HasCheckConstraint("CK_PasskeyRecoveryAdminChallenge_Time",
                "\"ExpiresAt\">\"CreatedAt\"");
        });
        b.Entity<PasskeyRecoveryRateState>().HasKey(x => new { x.UserId, x.Purpose });
        b.Entity<PasskeyRecoveryRateState>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<PasskeyRecoveryRateState>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryRateState>().ToTable("PasskeyRecoveryRateStates", t =>
            t.HasCheckConstraint("CK_PasskeyRecoveryRateState_Version", "\"RowVersion\">0"));
        b.Entity<PasskeyRecoveryMail>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryMail>().HasOne<PasskeyRecoveryOperation>().WithMany()
            .HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryMail>().HasIndex(x => new { x.Status, x.Due });
        b.Entity<PasskeyRecoveryMail>().HasIndex(x => new { x.OperationId, x.Kind });
        b.Entity<PasskeyRecoveryMail>().ToTable("PasskeyRecoveryMails", t => {
            t.HasCheckConstraint("CK_PasskeyRecoveryMail_Kind",
                "\"Kind\" IN ('RecoveryLink','RecoveryComplete')");
            t.HasCheckConstraint("CK_PasskeyRecoveryMail_State",
                "\"Status\" IN ('Pending','Sending','Sent','Failed','Cancelled') AND \"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_PasskeyRecoveryMail_Claim",
                "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_PasskeyRecoveryMail_ProofHash",
                "\"ProofHash\" IS NULL OR length(\"ProofHash\")=64");
        });
        b.Entity<PasskeyRecoveryAudit>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.AdminId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryAudit>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryAudit>().HasOne<PasskeyRecoveryOperation>().WithMany()
            .HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyRecoveryAudit>().HasIndex(x => new { x.OperationId, x.At });
        b.Entity<PasskeyRecoveryAudit>().ToTable("PasskeyRecoveryAudits", t => {
            t.HasCheckConstraint("CK_PasskeyRecoveryAudit_Action",
                "\"Action\" IN ('RecoveryStarted','RecoveryMailResent','RecoveryEmailConfirmed','RecoveryCompleted','RecoveryHostPrepared','RecoveryHostReset')");
            t.HasCheckConstraint("CK_PasskeyRecoveryAudit_Reason",
                "length(trim(\"Reason\")) BETWEEN 3 AND 500");
            t.HasCheckConstraint("CK_PasskeyRecoveryAudit_Actor",
                "((\"ActorType\"='Administrator' AND \"AdminId\" IS NOT NULL AND \"ActorId\"=\"AdminId\" AND \"BackupId\" IS NULL) OR (\"ActorType\"='HostOperator' AND \"AdminId\" IS NULL AND length(trim(\"ActorId\")) BETWEEN 1 AND 128 AND \"BackupId\" IS NOT NULL AND length(\"BackupId\")=64))");
        });
        b.Entity<EventImportOperation>().HasOne<SessionEvent>().WithMany()
            .HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventImportOperation>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventImportOperation>().ToTable("EventImportOperations", t => {
            t.HasCheckConstraint("CK_EventImportOperation_Hash", "length(\"Id\")=36 AND length(\"RequestHash\")=64");
            t.HasCheckConstraint("CK_EventImportOperation_Result", "\"ResultVersion\">0 AND \"NewSongs\">=0 AND \"NewTransitions\">=0 AND \"NewSongs\"+\"NewTransitions\">0 AND \"SkippedRows\">=0 AND \"AcceptedAt\">=0");
        });
        b.Entity<ManualNotificationPushActivationOperation>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationPushActivationOperation>().ToTable("ManualNotificationPushActivationOperations", t => {
            t.HasCheckConstraint("CK_ManualPushActivationOperation_Request", "length(\"Id\")=36 AND \"ExpectedEpoch\">=0 AND \"ResultEpoch\">=0");
            t.HasCheckConstraint("CK_ManualPushActivationOperation_Result", "(\"Changed\"=1 AND \"ExpectedEpoch\"<9223372036854775807 AND \"ResultEpoch\"=\"ExpectedEpoch\"+1) OR (\"Changed\"=0 AND \"ResultEpoch\"=\"ExpectedEpoch\")");
        });
        b.Entity<ManualNotificationPushPreparation>().HasKey(x => x.RecipientId);
        b.Entity<ManualNotificationPushPreparation>().HasOne<ManualNotificationRecipient>().WithOne()
            .HasForeignKey<ManualNotificationPushPreparation>(x => x.RecipientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationPushPreparation>().ToTable("ManualNotificationPushPreparations", t => {
            t.HasCheckConstraint("CK_ManualPushPreparation_Count", "\"DeviceCount\">=0 AND ((\"Outcome\"='Prepared' AND \"DeviceCount\">0) OR (\"Outcome\"<>'Prepared' AND \"DeviceCount\"=0))");
        });
        b.Entity<ManualNotificationPushDelivery>().HasOne<ManualNotificationPushPreparation>().WithMany()
            .HasForeignKey(x => x.RecipientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationPushDelivery>().HasIndex(x => new { x.RecipientId, x.DeviceId }).IsUnique();
        b.Entity<ManualNotificationPushDelivery>().HasIndex(x => new { x.State, x.DueAt });
        b.Entity<ManualNotificationPushDelivery>().ToTable("ManualNotificationPushDeliveries", t => {
            t.HasCheckConstraint("CK_ManualPushDelivery_Digests", "length(\"Id\")=64 AND length(\"BindingFingerprint\")=64");
            t.HasCheckConstraint("CK_ManualPushDelivery_State", "\"State\" IN ('Pending','Claimed','Unknown','Accepted','Expired','Suppressed','Failed')");
            t.HasCheckConstraint("CK_ManualPushDelivery_Attempts", "\"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_ManualPushDelivery_Claim", "(\"State\"='Claimed' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL AND \"Attempts\">0 AND \"LeaseUntil\"<=\"ExpiresAt\") OR (\"State\"<>'Claimed' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_ManualPushDelivery_Accepted", "(\"State\"='Accepted' AND \"ProviderAcceptedAt\" IS NOT NULL) OR (\"State\"<>'Accepted' AND \"ProviderAcceptedAt\" IS NULL)");
        });
        b.Entity<ManualNotificationPushActivation>().Property(x => x.Epoch).IsConcurrencyToken();
        b.Entity<ManualNotificationPushActivation>().ToTable("ManualNotificationPushActivations", t => {
            t.HasCheckConstraint("CK_ManualPushActivation_State", "\"Id\"=1 AND \"Epoch\">0 AND \"Enabled\" IN (0,1)");
        });
        b.Entity<ManualNotificationPushAdmission>().HasKey(x => x.OperationId);
        b.Entity<ManualNotificationPushAdmission>().HasOne<ManualNotificationOperation>().WithOne()
            .HasForeignKey<ManualNotificationPushAdmission>(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationPushAdmission>().ToTable("ManualNotificationPushAdmissions", t => {
            t.HasCheckConstraint("CK_ManualPushAdmission_Time", "\"AcceptedAt\">=0 AND \"AcceptedAt\"<=9223372036854775207 AND \"ExpiresAt\"=\"AcceptedAt\"+600");
            t.HasCheckConstraint("CK_ManualPushAdmission_Epoch", "\"Epoch\">0");
        });
        // 任意通知のメール送付（T58 PR-1）。受付記録（操作ごと1行）と宛先ごとの配信行。FK は Restrict だけ。
        b.Entity<ManualNotificationMailAdmission>().HasKey(x => x.OperationId);
        b.Entity<ManualNotificationMailAdmission>().Property(x => x.Mode).HasMaxLength(8).HasDefaultValue("On");
        b.Entity<ManualNotificationMailAdmission>().HasOne<ManualNotificationOperation>().WithOne()
            .HasForeignKey<ManualNotificationMailAdmission>(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationMailAdmission>().ToTable("ManualNotificationMailAdmissions", t => {
            t.HasCheckConstraint("CK_ManualMailAdmission_Operation", "substr(\"OperationId\",1,4)='mno:'");
            t.HasCheckConstraint("CK_ManualMailAdmission_Mode", "\"Mode\" IN ('On','Forced')");
            t.HasCheckConstraint("CK_ManualMailAdmission_Time", "\"AcceptedAt\" >= 0 AND \"ExpiresAt\" > \"AcceptedAt\"");
        });
        b.Entity<ManualNotificationMailDelivery>().HasKey(x => x.RecipientId);
        b.Entity<ManualNotificationMailDelivery>().Property(x => x.RecipientId).HasMaxLength(64);
        b.Entity<ManualNotificationMailDelivery>().Property(x => x.Status).HasMaxLength(16).HasDefaultValue("Pending");
        b.Entity<ManualNotificationMailDelivery>().Property(x => x.Claim).HasMaxLength(64);
        b.Entity<ManualNotificationMailDelivery>().Property(x => x.Error).HasMaxLength(32);
        b.Entity<ManualNotificationMailDelivery>().HasOne<ManualNotificationRecipient>().WithOne()
            .HasForeignKey<ManualNotificationMailDelivery>(x => x.RecipientId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationMailDelivery>().HasIndex(x => new { x.Status, x.Due });
        b.Entity<ManualNotificationMailDelivery>().ToTable("ManualNotificationMailDeliveries", t => {
            t.HasCheckConstraint("CK_ManualMailDelivery_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
            t.HasCheckConstraint("CK_ManualMailDelivery_Attempts", "\"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_ManualMailDelivery_Times", "\"Due\" >= 0 AND \"Expires\" >= 0");
            t.HasCheckConstraint("CK_ManualMailDelivery_Claim", "(\"Status\" = 'Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\" <> 'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_ManualMailDelivery_Sent", "(\"Status\" = 'Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\" <> 'Sent' AND \"SentAt\" IS NULL)");
        });
        b.Entity<ManualNotificationOperation>().HasAlternateKey(x => new { x.EventId, x.Id });
        b.Entity<ManualNotificationOperation>().HasIndex(x => new { x.EventId, x.ActorId, x.AcceptedAt, x.Id });
        b.Entity<ManualNotificationOperation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationOperation>().ToTable("ManualNotificationOperations", t => {
            t.HasCheckConstraint("CK_ManualNotificationOperation_Hashes", "length(\"RequestHash\")=64 AND length(\"PreviewFingerprint\")=64");
            t.HasCheckConstraint("CK_ManualNotificationOperation_Text", "length(trim(\"Subject\")) BETWEEN 1 AND 80 AND length(trim(\"Body\")) BETWEEN 1 AND 2000");
            t.HasCheckConstraint("CK_ManualNotificationOperation_Count", "\"RecipientCount\">0");
            t.HasCheckConstraint("CK_ManualNotificationOperation_PushMode", "\"PushMode\" IN ('Off','On','Forced')");
            t.HasCheckConstraint("CK_ManualNotificationOperation_ForceReason", "(\"PushMode\"='Forced' AND \"ForceReason\" IS NOT NULL AND length(trim(\"ForceReason\")) BETWEEN 1 AND 200) OR (\"PushMode\"<>'Forced' AND \"ForceReason\" IS NULL)");
        });
        b.Entity<ManualNotificationOperation>().Property(x => x.PushMode).HasDefaultValue("On");
        b.Entity<ManualNotificationOperation>().Property(x => x.ForceReason).HasMaxLength(200);
        b.Entity<ManualNotificationOperation>().Property(x => x.ConfirmMode).HasDefaultValue("None");
        b.Entity<ManualNotificationRecipient>().HasOne<ManualNotificationOperation>().WithMany().HasForeignKey(x => new { x.EventId, x.OperationId }).HasPrincipalKey(x => new { x.EventId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationRecipient>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationRecipient>().HasOne<Message>().WithMany().HasForeignKey(x => x.Id).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ManualNotificationRecipient>().HasIndex(x => new { x.OperationId, x.UserId }).IsUnique();
        b.Entity<ManualNotificationRecipient>().ToTable("ManualNotificationRecipients", t => {
            t.HasCheckConstraint("CK_ManualNotificationRecipient_Id", "length(\"Id\")=64");
            t.HasCheckConstraint("CK_ManualNotificationRecipient_Pending", "\"PushState\"='Pending'");
        });
        b.Entity<NoticeQuestionSet>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoticeQuestionSet>().HasIndex(x => new { x.OwnerId, x.DeletedAt });
        b.Entity<NoticeQuestionSet>().ToTable("NoticeQuestionSets", t => t.HasCheckConstraint("CK_NoticeQuestionSets_Name", "length(trim(\"Name\")) BETWEEN 1 AND 80"));
        b.Entity<NoticeQuestion>().HasOne<NoticeQuestionSet>().WithMany().HasForeignKey(x => x.SetId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoticeQuestion>().HasIndex(x => new { x.SetId, x.SortOrder });
        b.Entity<NoticeQuestion>().ToTable("NoticeQuestions", t => {
            t.HasCheckConstraint("CK_NoticeQuestions_Text", "length(trim(\"Text\")) BETWEEN 1 AND 200");
            t.HasCheckConstraint("CK_NoticeQuestions_Type", "\"Type\" IN ('YesNo','Text')");
        });
        b.Entity<NoticeOperationQuestion>().HasOne<ManualNotificationOperation>().WithMany().HasForeignKey(x => x.OperationId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoticeOperationQuestion>().HasIndex(x => new { x.OperationId, x.SortOrder });
        b.Entity<NoticeOperationQuestion>().ToTable("NoticeOperationQuestions", t => {
            t.HasCheckConstraint("CK_NoticeOperationQuestions_Text", "length(trim(\"Text\")) BETWEEN 1 AND 200");
            t.HasCheckConstraint("CK_NoticeOperationQuestions_Type", "\"Type\" IN ('YesNo','Text')");
        });
        b.Entity<NoticeAnswer>().HasKey(x => new { x.QuestionId, x.UserId });
        b.Entity<NoticeAnswer>().HasOne<NoticeOperationQuestion>().WithMany().HasForeignKey(x => x.QuestionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoticeAnswer>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoticeAnswer>().ToTable("NoticeAnswers", t => t.HasCheckConstraint("CK_NoticeAnswers_Value", "\"Value\" IS NULL OR length(\"Value\") <= 2000"));
        b.Entity<EventParticipantQr>().HasKey(x=>new{x.EventId,x.UserId});
        b.Entity<EventParticipantQr>().Property(x=>x.RowVersion).IsConcurrencyToken();
        b.Entity<EventParticipantQr>().HasIndex(x=>x.TokenHash).IsUnique();
        b.Entity<EventParticipantQr>().HasIndex(x=>new{x.EventId,x.ShortCodeHash}).IsUnique();
        b.Entity<EventParticipantQr>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventParticipantQr>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventParticipantQr>().ToTable("EventParticipantQrs",t=>{t.HasCheckConstraint("CK_ParticipantQr_Hash","length(\"TokenHash\")=64");t.HasCheckConstraint("CK_ParticipantQr_Version","\"RowVersion\">0");t.HasCheckConstraint("CK_ParticipantQr_ShortCode","\"ShortCodeHash\" IS NULL OR length(\"ShortCodeHash\")=64");});
        b.Entity<EventQrRead>().HasAlternateKey(x=>new{x.EventId,x.UserId,x.Id});
        b.Entity<EventQrRead>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQrRead>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQrRead>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQrRead>().HasIndex(x=>new{x.EventId,x.At,x.Id});
        b.Entity<EventQrRead>().ToTable("EventQrReads",t=>t.HasCheckConstraint("CK_QrRead_Version","\"TokenVersion\">0"));
        b.Entity<EventQrOperation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQrOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQrOperation>().ToTable("EventQrOperations",t=>{t.HasCheckConstraint("CK_QrOperation_Kind","\"Kind\" IN ('Issue','Read')");t.HasCheckConstraint("CK_QrOperation_Hash","length(\"RequestHash\")=64");});
        b.Entity<EventReceptionState>().HasKey(x=>new{x.EventId,x.UserId});
        b.Entity<EventReceptionState>().Property(x=>x.RowVersion).IsConcurrencyToken();
        b.Entity<EventReceptionState>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventReceptionState>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventReceptionState>().ToTable("EventReceptionStates",t=>t.HasCheckConstraint("CK_ReceptionState_Version","\"RowVersion\">=0"));
        b.Entity<EventReception>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventReception>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventReception>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventReception>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.CancelledBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventReception>().HasOne<EventQrRead>().WithMany().HasForeignKey(x=>new{x.EventId,x.UserId,x.ReadId}).HasPrincipalKey(x=>new{x.EventId,x.UserId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventReception>().HasIndex(x=>new{x.EventId,x.UserId}).IsUnique().HasFilter("\"CancelledAt\" IS NULL");
        b.Entity<EventReception>().HasIndex(x=>new{x.EventId,x.UserId,x.At,x.Id});
        b.Entity<EventReception>().ToTable("EventReceptions",t=>{
            t.HasCheckConstraint("CK_Reception_Method","(\"Method\"='Manual' AND \"ReadId\" IS NULL) OR (\"Method\"='QR' AND \"ReadId\" IS NOT NULL)");
            t.HasCheckConstraint("CK_Reception_Note","length(\"Note\")<=500");
            t.HasCheckConstraint("CK_Reception_Cancel","(\"CancelledAt\" IS NULL AND \"CancelledBy\" IS NULL) OR (\"CancelledAt\" IS NOT NULL AND \"CancelledBy\" IS NOT NULL)");
        });
        b.Entity<ReceptionOperation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ReceptionOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ReceptionOperation>().HasOne<EventReception>().WithMany().HasForeignKey(x=>x.ReceptionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ReceptionOperation>().ToTable("ReceptionOperations",t=>{
            t.HasCheckConstraint("CK_ReceptionOperation_Kind","\"Kind\" IN ('Complete','Cancel')");
            t.HasCheckConstraint("CK_ReceptionOperation_Hash","length(\"RequestHash\")=64");
        });
        b.Entity<EventComment>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventComment>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventComment>().HasIndex(x=>new{x.EventId,x.CreatedAt,x.Id});
        b.Entity<EventComment>().ToTable("EventComments",t=>t.HasCheckConstraint("CK_EventComments_Body","length(trim(\"Body\"))>=3"));
        b.Entity<CommentOperation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CommentOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<CommentOperation>().ToTable("CommentOperations",t=>{
            t.HasCheckConstraint("CK_CommentOperation_Kind","\"Kind\" IN ('Post','Delete')");
            t.HasCheckConstraint("CK_CommentOperation_Hash","length(\"RequestHash\")=64");
        });

        b.Entity<EventPushDelivery>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventPushDelivery>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventPushDelivery>().HasIndex(x=>new{x.EventId,x.EntryId,x.UserId,x.DeviceId}).IsUnique();
        b.Entity<EventPushDelivery>().HasIndex(x=>new{x.Status,x.Due});
        b.Entity<EventPushDelivery>().ToTable("EventPushDeliveries",t=>{
            t.HasCheckConstraint("CK_EventPushDelivery_Status","\"Status\" IN ('Pending','Sending','Accepted','Cancelled','Failed')");
            t.HasCheckConstraint("CK_EventPushDelivery_Kind","\"Kind\" IN ('OpeningReminder','SongPreparation','PartStart')");
            t.HasCheckConstraint("CK_EventPushDelivery_Version","\"RuleVersion\">0 AND \"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_EventPushDelivery_Claim","(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_EventPushDelivery_Accepted","(\"Status\"='Accepted' AND \"AcceptedAt\" IS NOT NULL) OR (\"Status\"<>'Accepted' AND \"AcceptedAt\" IS NULL)");
        });
        b.Entity<EventMailDelivery>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<EventMailDelivery>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventMailDelivery>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventMailDelivery>().HasIndex(x=>new{x.EventId,x.EntryId,x.UserId}).IsUnique();
        b.Entity<EventMailDelivery>().HasIndex(x=>new{x.Status,x.Due});
        b.Entity<EventMailDelivery>().HasIndex(x=>x.UserId);
        b.Entity<EventMailDelivery>().ToTable("EventMailDeliveries",t=>{
            t.HasCheckConstraint("CK_EventMailDelivery_Status","\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
            t.HasCheckConstraint("CK_EventMailDelivery_Kind","\"Kind\" IN ('OpeningReminder','SongPreparation','PartStart')");
            t.HasCheckConstraint("CK_EventMailDelivery_Version","\"RuleVersion\">0 AND \"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_EventMailDelivery_Claim","(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_EventMailDelivery_Sent","(\"Status\"='Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\"<>'Sent' AND \"SentAt\" IS NULL)");
        });
        b.Entity<EventPushRule>().HasKey(x=>new{x.EventId,x.Kind});
        b.Entity<EventPushRule>().Property(x=>x.Version).IsConcurrencyToken();
        b.Entity<EventPushRule>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventPushRule>().ToTable("EventPushRules",t=>{
            t.HasCheckConstraint("CK_EventPushRule_Kind","\"Kind\" IN ('OpeningReminder','SongPreparation')");
            t.HasCheckConstraint("CK_EventPushRule_Version","\"Version\">0");
            t.HasCheckConstraint("CK_EventPushRule_Arming","(\"Enabled\"=1 AND \"ArmedAt\" IS NOT NULL AND \"ArmedProgressVersion\" IS NOT NULL AND \"ArmedProgressVersion\">=0) OR (\"Enabled\"=0 AND \"ArmedAt\" IS NULL AND \"ArmedProgressVersion\" IS NULL)");
        });
        b.Entity<PartStartPreference>().HasKey(x=>new{x.EventId,x.UserId,x.PartId});
        b.Entity<PartStartPreference>().Property(x=>x.Version).IsConcurrencyToken();
        b.Entity<PartStartPreference>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PartStartPreference>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PartStartPreference>().ToTable("PartStartPreferences",t=>{
            t.HasCheckConstraint("CK_PartStartPreference_Version","\"Version\">0");
            t.HasCheckConstraint("CK_PartStartPreference_Enabled","\"Enabled\" IN (0,1)");
            t.HasCheckConstraint("CK_PartStartPreference_Part","length(\"PartId\") BETWEEN 1 AND 100");
        });
        b.Entity<Audit>().Property(x => x.Detail).HasMaxLength(1000);
        b.Entity<Audit>().Property(x => x.BeforeState).HasMaxLength(4000);
        b.Entity<Audit>().Property(x => x.AfterState).HasMaxLength(4000);
        b.Entity<Audit>().ToTable("Audits", t =>
        {
            t.HasCheckConstraint("CK_Audit_Detail", "\"Detail\" IS NULL OR length(\"Detail\") BETWEEN 1 AND 1000");
            t.HasCheckConstraint("CK_Audit_State", "(\"BeforeState\" IS NULL OR length(\"BeforeState\") BETWEEN 1 AND 4000) AND (\"AfterState\" IS NULL OR length(\"AfterState\") BETWEEN 1 AND 4000)");
        });
        b.Entity<UserNotificationPreference>().HasKey(x=>x.UserId);
        b.Entity<UserNotificationPreference>().Property(x=>x.ManualMailOptedIn).HasDefaultValue(false);
        b.Entity<UserNotificationPreference>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<UserNotificationPreference>().Property(x=>x.Version).IsConcurrencyToken();
        b.Entity<UserNotificationPreference>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserNotificationPreference>().ToTable("UserNotificationPreferences",t=>{
            t.HasCheckConstraint("CK_UserNotificationPreference_Version","\"Version\">0");
            t.HasCheckConstraint("CK_UserNotificationPreference_Flags","\"ManualPushOptedOut\" IN (0,1) AND \"DailyDigestOptedOut\" IN (0,1) AND \"ManualMailOptedIn\" IN (0,1)");
        });
        // 通知の既定とイベントごとの設定（T64）。削除の挙動は既存の通知設定と同じ Restrict：利用者・イベントは物理削除せず（無効化・論理削除）、設定の行を巻き込んで消さない（誤って消えると本人の選択が失われるため）。
        b.Entity<UserEventNotificationDefault>().HasKey(x=>x.UserId);
        b.Entity<UserEventNotificationDefault>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<UserEventNotificationDefault>().Property(x=>x.Version).IsConcurrencyToken();
        b.Entity<UserEventNotificationDefault>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserEventNotificationDefault>().ToTable("UserEventNotificationDefaults",t=>{
            t.HasCheckConstraint("CK_UserEventNotificationDefault_Version","\"Version\">0");
            t.HasCheckConstraint("CK_UserEventNotificationDefault_Flags","\"PushOpening\" IN (0,1) AND \"PushPreparation\" IN (0,1) AND \"PushPartStart\" IN (0,1) AND \"MailOpening\" IN (0,1) AND \"MailPreparation\" IN (0,1) AND \"MailPartStart\" IN (0,1)");
        });
        // 最終ログイン（要件F01）。利用者は物理削除しない（Restrict）。行なし＝不明。
        b.Entity<UserLastLogin>().HasKey(x=>x.UserId);
        b.Entity<UserLastLogin>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<UserLastLogin>().HasOne<ApplicationUser>().WithOne().HasForeignKey<UserLastLogin>(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserLastLogin>().ToTable("UserLastLogins",t=>t.HasCheckConstraint("CK_UserLastLogin_At","\"LastLoginAt\">0"));
        // 本人宛てのサービス通知のオフ設定（行なし＝オン）。利用者は物理削除しない（Restrict）。
        b.Entity<UserServiceNoticeOptOut>().HasKey(x=>new{x.UserId,x.Kind});
        b.Entity<UserServiceNoticeOptOut>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<UserServiceNoticeOptOut>().Property(x=>x.Kind).HasMaxLength(64);
        b.Entity<UserServiceNoticeOptOut>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserServiceNoticeOptOut>().ToTable("UserServiceNoticeOptOuts",t=>t.HasCheckConstraint("CK_UserServiceNoticeOptOut_ChangedAt","\"ChangedAt\">0"));
        // 本人の通知の種類ごとの受け取り設定。行なし＝既定。フラグは0/1、何分前はNULLか1〜1440、版は1以上。
        b.Entity<UserNotificationKindSetting>().HasKey(x=>new{x.UserId,x.Kind});
        b.Entity<UserNotificationKindSetting>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<UserNotificationKindSetting>().Property(x=>x.Kind).HasMaxLength(64);
        b.Entity<UserNotificationKindSetting>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserNotificationKindSetting>().ToTable("UserNotificationKindSettings",t=>{
            t.HasCheckConstraint("CK_UserNotificationKindSetting_Flags","\"MailEnabled\" IN (0,1) AND \"PushEnabled\" IN (0,1)");
            t.HasCheckConstraint("CK_UserNotificationKindSetting_Lead","\"LeadMinutes\" IS NULL OR (\"LeadMinutes\">=1 AND \"LeadMinutes\"<=1440)");
            t.HasCheckConstraint("CK_UserNotificationKindSetting_Version","\"Version\">=1 AND \"ChangedAt\">0");
        });
        // アクセスした端末の最小の記録（種類・ブラウザー・OSの粗い分類）。同じ分類は1行にまとめる。
        b.Entity<AccountDevice>().HasKey(x=>x.Id);
        b.Entity<AccountDevice>().Property(x=>x.Id).HasMaxLength(64);
        b.Entity<AccountDevice>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<AccountDevice>().Property(x=>x.DeviceClass).HasMaxLength(16);
        b.Entity<AccountDevice>().Property(x=>x.Browser).HasMaxLength(32);
        b.Entity<AccountDevice>().Property(x=>x.Os).HasMaxLength(32);
        b.Entity<AccountDevice>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AccountDevice>().HasIndex(x=>new{x.UserId,x.DeviceClass,x.Browser,x.Os}).IsUnique().HasDatabaseName("IX_AccountDevices_UserId_Class_Browser_Os");
        b.Entity<AccountDevice>().ToTable("AccountDevices",t=>{
            t.HasCheckConstraint("CK_AccountDevice_Class","\"DeviceClass\" IN ('pc','smartphone','tablet','other')");
            t.HasCheckConstraint("CK_AccountDevice_Times","\"FirstSeenAt\">0 AND \"LastSeenAt\">=\"FirstSeenAt\"");
        });
        b.Entity<EventNotificationSetting>().HasKey(x=>new{x.EventId,x.UserId});
        b.Entity<EventNotificationSetting>().Property(x=>x.UserId).HasMaxLength(450);
        b.Entity<EventNotificationSetting>().Property(x=>x.Version).IsConcurrencyToken();
        b.Entity<EventNotificationSetting>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventNotificationSetting>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventNotificationSetting>().ToTable("EventNotificationSettings",t=>{
            t.HasCheckConstraint("CK_EventNotificationSetting_Version","\"Version\">0");
            t.HasCheckConstraint("CK_EventNotificationSetting_Flags","\"PushOpening\" IN (0,1) AND \"PushPreparation\" IN (0,1) AND \"PushPartStart\" IN (0,1) AND \"MailOpening\" IN (0,1) AND \"MailPreparation\" IN (0,1) AND \"MailPartStart\" IN (0,1)");
            t.HasCheckConstraint("CK_EventNotificationSetting_Copied","\"CopiedFromDefaultAt\" IS NULL OR \"CopiedFromDefaultAt\">0");
        });
        b.Entity<NotificationScheduleState>().HasKey(x=>x.EventId);
        b.Entity<NotificationScheduleState>().Property(x=>x.Version).IsConcurrencyToken();
        b.Entity<NotificationScheduleState>().HasOne<SessionEvent>().WithOne().HasForeignKey<NotificationScheduleState>(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NotificationScheduleState>().ToTable("NotificationScheduleStates",t=>t.HasCheckConstraint("CK_NotificationSchedule_Versions","\"Version\">0 AND \"EventVersion\">=0 AND \"ProgressVersion\">=0"));
        b.Entity<NotificationReservation>().HasKey(x=>new{x.EventId,x.Id});
        b.Entity<NotificationReservation>().HasOne<NotificationScheduleState>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NotificationReservation>().HasIndex(x=>new{x.State,x.DueAt});
        b.Entity<NotificationReservation>().ToTable("NotificationReservations",t=>{
            t.HasCheckConstraint("CK_Reservation_State","\"State\" IN ('Planned','Due','WaitingActual','Cancelled')");
            t.HasCheckConstraint("CK_Reservation_Reason","(\"State\"='Cancelled' AND \"CancelReason\" IS NOT NULL AND \"CancelReason\" IN ('PartRemoved','TargetStarted')) OR (\"State\"<>'Cancelled' AND \"CancelReason\" IS NULL)");
            t.HasCheckConstraint("CK_Reservation_Time","(\"State\"='WaitingActual' AND \"DueAt\" IS NULL AND \"ReferenceAt\" IS NULL) OR (\"State\" IN ('Planned','Due') AND \"DueAt\" IS NOT NULL AND \"ReferenceAt\" IS NOT NULL) OR \"State\"='Cancelled'");
            t.HasCheckConstraint("CK_Reservation_Kind","\"Kind\" IN ('OpeningReminder','SongPreparation')");
            t.HasCheckConstraint("CK_Reservation_Version","\"Version\">0");
        });
        b.Entity<DailyDigestRun>().HasKey(x=>x.Day);
        b.Entity<DailyDigestRun>().ToTable("DailyDigestRuns",t=>t.HasCheckConstraint("CK_DailyDigestRun_Day","length(\"Day\")=10 AND date(\"Day\") IS NOT NULL AND date(\"Day\")=\"Day\""));
        b.Entity<DailyDigestMail>().HasIndex(x=>new{x.Day,x.UserId}).IsUnique();
        b.Entity<DailyDigestMail>().HasIndex(x=>new{x.Status,x.Due});
        b.Entity<DailyDigestMail>().HasOne<DailyDigestRun>().WithMany().HasForeignKey(x=>x.Day).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DailyDigestMail>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DailyDigestMail>().ToTable("DailyDigestMails",t=>{
            t.HasCheckConstraint("CK_DailyDigestMail_Status","\"Status\" IN ('Pending','Sending','Sent','Failed','Cancelled')");
            t.HasCheckConstraint("CK_DailyDigestMail_Attempts","\"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_DailyDigestMail_Claim","(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_DailyDigestMail_Sent","(\"Status\"='Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\"<>'Sent' AND \"SentAt\" IS NULL)");
        });
        b.Entity<BusinessNotification>().HasOne<RegistrationOperation>().WithOne().HasForeignKey<BusinessNotification>(x=>x.Id).OnDelete(DeleteBehavior.Restrict);
        b.Entity<BusinessNotification>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<BusinessNotification>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<BusinessNotification>().HasIndex(x=>new{x.Status,x.Due});
        b.Entity<BusinessNotification>().ToTable("BusinessNotifications",t=>{
            t.HasCheckConstraint("CK_BusinessNotifications_Kind","\"Kind\" IN ('Register','Release','Answers')");
            t.HasCheckConstraint("CK_BusinessNotifications_Status","\"Status\" IN ('Pending','Sending','Sent','Failed','Cancelled')");
            t.HasCheckConstraint("CK_BusinessNotifications_Attempts","\"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_BusinessNotifications_Claim","(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_BusinessNotifications_Sent","(\"Status\"='Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\"<>'Sent' AND \"SentAt\" IS NULL)");
        });
        b.Entity<RevokedAuthSession>().HasKey(x => x.TokenHash);
        b.Entity<RevokedAuthSession>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ServiceSettings>().ToTable("ServiceSettings", t => {
            t.HasCheckConstraint("CK_ServiceSettings_Id", "\"Id\" = 1");
            t.HasCheckConstraint("CK_ServiceSettings_DeliveryRetentionDays", "\"DeliveryRetentionDays\" >= -1");
            t.HasCheckConstraint("CK_ServiceSettings_DailyDigestHourJst", "\"DailyDigestHourJst\" BETWEEN 0 AND 23");
        });
        b.Entity<ServiceSettings>().Property(x => x.DeliveryRetentionDays).HasDefaultValue(90);
        b.Entity<ServiceSettings>().Property(x => x.DailyDigestHourJst).HasDefaultValue(8);
        b.Entity<ServiceSettings>().Property(x => x.DailyDigestMinuteJst).HasDefaultValue(0);
        b.Entity<ServiceSettings>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<BackupSchedule>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<BackupSchedule>().Property(x => x.Version).IsConcurrencyToken();
        b.Entity<BackupSchedule>().Property(x => x.UpdatedBy).HasMaxLength(450);
        b.Entity<BackupSchedule>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UpdatedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<BackupSchedule>().ToTable("BackupSchedules", t => {
            t.HasCheckConstraint("CK_BackupSchedule_Id", "\"Id\" = 1");
            t.HasCheckConstraint("CK_BackupSchedule_Time", "\"TimeOfDayMinutesJst\" BETWEEN 0 AND 1439");
            t.HasCheckConstraint("CK_BackupSchedule_Version", "\"Version\" > 0 AND \"UpdatedAt\" >= 0");
        });
        b.Entity<EventRollbackOperation>().HasKey(x => x.Id);
        b.Entity<EventRollbackOperation>().Property(x => x.Id).HasMaxLength(68);
        b.Entity<EventRollbackOperation>().Property(x => x.ActorId).HasMaxLength(450);
        b.Entity<EventRollbackOperation>().Property(x => x.RequestHash).HasMaxLength(64);
        b.Entity<EventRollbackOperation>().Property(x => x.SnapshotId).HasMaxLength(32);
        b.Entity<EventRollbackOperation>().Property(x => x.SnapshotKind).HasMaxLength(8);
        b.Entity<EventRollbackOperation>().Property(x => x.PreRollbackSnapshotId).HasMaxLength(32);
        b.Entity<EventRollbackOperation>().Property(x => x.PreviewFingerprint).HasMaxLength(64);
        b.Entity<EventRollbackOperation>().Property(x => x.Reason).HasMaxLength(200);
        b.Entity<EventRollbackOperation>().Property(x => x.NotificationState).HasMaxLength(16).HasDefaultValue("Unconnected");
        b.Entity<EventRollbackOperation>().Property(x => x.ResultJson).HasMaxLength(16384);
        b.Entity<EventRollbackOperation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventRollbackOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventRollbackOperation>().HasIndex(x => new { x.EventId, x.AcceptedAt });
        b.Entity<EventRollbackOperation>().HasIndex(x => x.ActorId);
        b.Entity<EventRollbackOperation>().ToTable("EventRollbackOperations", t => {
            t.HasCheckConstraint("CK_EventRollbackOperations_Id", "length(\"Id\") = 68 AND substr(\"Id\", 1, 4) = 'erb:'");
            t.HasCheckConstraint("CK_EventRollbackOperations_Hashes", "length(\"RequestHash\") = 64 AND length(\"PreviewFingerprint\") = 64");
            t.HasCheckConstraint("CK_EventRollbackOperations_Snapshot", "length(\"SnapshotId\") = 32 AND length(\"PreRollbackSnapshotId\") = 32 AND \"SnapshotKind\" IN ('auto','manual','prerb')");
            t.HasCheckConstraint("CK_EventRollbackOperations_Times", "\"SnapshotAt\" >= 0 AND \"PreRollbackAt\" >= 0 AND \"AcceptedAt\" >= 0");
            t.HasCheckConstraint("CK_EventRollbackOperations_Reason", "length(\"Reason\") BETWEEN 1 AND 200");
            t.HasCheckConstraint("CK_EventRollbackOperations_Affected", "\"AffectedUsers\" >= 0");
            t.HasCheckConstraint("CK_EventRollbackOperations_Notification", "\"NotificationState\" IN ('Unconnected','Queued','NotRequired')");
            t.HasCheckConstraint("CK_EventRollbackOperations_Result", "json_valid(\"ResultJson\") AND length(\"ResultJson\") <= 16384");
        });
        b.Entity<EventRollbackAffectedUser>().HasKey(x => new { x.OperationId, x.UserId });
        b.Entity<EventRollbackAffectedUser>().Property(x => x.OperationId).HasMaxLength(68);
        b.Entity<EventRollbackAffectedUser>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<EventRollbackAffectedUser>().Property(x => x.Change).HasMaxLength(8);
        b.Entity<EventRollbackAffectedUser>().Property(x => x.UserStatus).HasMaxLength(8);
        b.Entity<EventRollbackAffectedUser>().Property(x => x.ChangeHash).HasMaxLength(64);
        b.Entity<EventRollbackAffectedUser>().Property(x => x.NoticeState).HasMaxLength(8).HasDefaultValue("Pending");
        b.Entity<EventRollbackAffectedUser>().HasOne<EventRollbackOperation>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventRollbackAffectedUser>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventRollbackAffectedUser>().HasIndex(x => x.UserId);
        b.Entity<EventRollbackAffectedUser>().ToTable("EventRollbackAffectedUsers", t => {
            t.HasCheckConstraint("CK_EventRollbackAffectedUsers_Change", "\"Change\" IN ('added','removed','changed')");
            t.HasCheckConstraint("CK_EventRollbackAffectedUsers_Status", "\"UserStatus\" IN ('active','disabled')");
            t.HasCheckConstraint("CK_EventRollbackAffectedUsers_Hash", "length(\"ChangeHash\") = 64");
            t.HasCheckConstraint("CK_EventRollbackAffectedUsers_Notice", "\"NoticeState\" IN ('Pending','Skipped','Queued')");
        });
        b.Entity<EventRollbackMail>().HasKey(x => x.Id);
        b.Entity<EventRollbackMail>().Property(x => x.Id).HasMaxLength(64);
        b.Entity<EventRollbackMail>().Property(x => x.OperationId).HasMaxLength(68);
        b.Entity<EventRollbackMail>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<EventRollbackMail>().Property(x => x.Status).HasMaxLength(16).HasDefaultValue("Pending");
        b.Entity<EventRollbackMail>().Property(x => x.Claim).HasMaxLength(64);
        b.Entity<EventRollbackMail>().Property(x => x.Error).HasMaxLength(32);
        b.Entity<EventRollbackMail>().HasOne<EventRollbackOperation>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventRollbackMail>().HasOne<SessionEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventRollbackMail>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventRollbackMail>().HasIndex(x => new { x.OperationId, x.UserId }).IsUnique();
        b.Entity<EventRollbackMail>().HasIndex(x => new { x.Status, x.Due });
        b.Entity<EventRollbackMail>().HasIndex(x => x.EventId);
        b.Entity<EventRollbackMail>().HasIndex(x => x.UserId);
        b.Entity<EventRollbackMail>().ToTable("EventRollbackMails", t => {
            t.HasCheckConstraint("CK_EventRollbackMails_Id", "length(\"Id\") = 64");
            t.HasCheckConstraint("CK_EventRollbackMails_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
            t.HasCheckConstraint("CK_EventRollbackMails_Attempts", "\"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_EventRollbackMails_Times", "\"ChangedAt\" >= 0 AND \"Due\" >= 0 AND \"Expires\" >= 0");
            t.HasCheckConstraint("CK_EventRollbackMails_Claim", "(\"Status\" = 'Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\" <> 'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_EventRollbackMails_Sent", "(\"Status\" = 'Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\" <> 'Sent' AND \"SentAt\" IS NULL)");
        });
        b.Entity<MailTemplate>().HasKey(x => x.KindId);
        b.Entity<MailTemplate>().Property(x => x.KindId).HasMaxLength(64).ValueGeneratedNever();
        b.Entity<MailTemplate>().Property(x => x.Version).IsConcurrencyToken();
        b.Entity<MailTemplate>().Property(x => x.UpdatedBy).HasMaxLength(450);
        b.Entity<MailTemplate>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UpdatedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<MailTemplate>().ToTable("MailTemplates", t => {
            t.HasCheckConstraint("CK_MailTemplates_KindId", "length(\"KindId\") BETWEEN 1 AND 64 AND \"KindId\" GLOB '[a-z]*' AND \"KindId\" NOT GLOB '*[^a-z0-9._]*'");
            t.HasCheckConstraint("CK_MailTemplates_Content", "(\"SubjectTemplate\" IS NULL AND \"BodyTemplate\" IS NULL) OR (\"SubjectTemplate\" IS NOT NULL AND \"BodyTemplate\" IS NOT NULL AND length(\"SubjectTemplate\") BETWEEN 1 AND 120 AND length(\"BodyTemplate\") BETWEEN 1 AND 4000)");
            t.HasCheckConstraint("CK_MailTemplates_Version", "\"Version\" >= 1 AND \"UpdatedAt\" >= 0");
        });
        b.Entity<MailTemplateSettings>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<MailTemplateSettings>().Property(x => x.ServiceName).HasMaxLength(30).HasDefaultValue("SEM");
        b.Entity<MailTemplateSettings>().Property(x => x.Signature).HasMaxLength(200).HasDefaultValue("");
        b.Entity<MailTemplateSettings>().Property(x => x.Version).IsConcurrencyToken();
        b.Entity<MailTemplateSettings>().Property(x => x.UpdatedBy).HasMaxLength(450);
        b.Entity<MailTemplateSettings>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UpdatedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<MailTemplateSettings>().ToTable("MailTemplateSettings", t => {
            t.HasCheckConstraint("CK_MailTemplateSettings_Id", "\"Id\" = 1");
            t.HasCheckConstraint("CK_MailTemplateSettings_ServiceName", "length(\"ServiceName\") BETWEEN 1 AND 30");
            t.HasCheckConstraint("CK_MailTemplateSettings_Signature", "length(\"Signature\") <= 200");
            t.HasCheckConstraint("CK_MailTemplateSettings_Version", "\"Version\" >= 1 AND \"UpdatedAt\" >= 0");
        });
        b.Entity<MailSettingsRevision>().Property(x => x.Id).HasMaxLength(36);
        b.Entity<MailSettingsRevision>().Property(x => x.Host).HasMaxLength(253);
        b.Entity<MailSettingsRevision>().Property(x => x.Username).HasMaxLength(256);
        b.Entity<MailSettingsRevision>().Property(x => x.FromAddress).HasMaxLength(254);
        b.Entity<MailSettingsRevision>().Property(x => x.FromDisplayName).HasMaxLength(64);
        b.Entity<MailSettingsRevision>().Property(x => x.CreatedBy).HasMaxLength(450);
        b.Entity<MailSettingsRevision>().Property(x => x.VerifiedBy).HasMaxLength(450);
        b.Entity<MailSettingsRevision>().Property(x => x.State).HasMaxLength(16);
        b.Entity<MailSettingsRevision>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<MailSettingsRevision>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<MailSettingsRevision>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.VerifiedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<MailSettingsRevision>().ToTable("MailSettingsRevisions", t => {
            t.HasCheckConstraint("CK_MailSettingsRevision_Id", "length(\"Id\") = 36");
            t.HasCheckConstraint("CK_MailSettingsRevision_Host", "length(\"Host\") BETWEEN 1 AND 253");
            t.HasCheckConstraint("CK_MailSettingsRevision_Port", "\"Port\" IN (587,465,2525)");
            t.HasCheckConstraint("CK_MailSettingsRevision_Security", "\"Security\" IN (0,1)");
            t.HasCheckConstraint("CK_MailSettingsRevision_Username", "\"Username\" IS NULL OR length(\"Username\") BETWEEN 1 AND 256");
            // 平文を置けない：BLOB だけ・Data Protection の保護済みペイロードの先頭（magic header 09F0C9F0）・長さの上下限。
            t.HasCheckConstraint("CK_MailSettingsRevision_Password", "\"ProtectedPassword\" IS NULL OR (typeof(\"ProtectedPassword\") = 'blob' AND length(\"ProtectedPassword\") BETWEEN 36 AND 8192 AND substr(\"ProtectedPassword\", 1, 4) = X'09F0C9F0')");
            t.HasCheckConstraint("CK_MailSettingsRevision_Credentials", "(\"Username\" IS NULL) = (\"ProtectedPassword\" IS NULL)");
            t.HasCheckConstraint("CK_MailSettingsRevision_From", "length(\"FromAddress\") BETWEEN 3 AND 254 AND length(\"FromDisplayName\") BETWEEN 1 AND 64");
            t.HasCheckConstraint("CK_MailSettingsRevision_State", "\"State\" IN ('Draft','Verified','Superseded') AND \"RowVersion\" > 0 AND \"CreatedAt\" >= 0");
            t.HasCheckConstraint("CK_MailSettingsRevision_Verified", "(\"VerifiedAt\" IS NULL) = (\"VerifiedBy\" IS NULL) AND (\"VerifiedAt\" IS NULL OR \"VerifiedAt\" >= \"CreatedAt\") AND (\"State\" <> 'Verified' OR \"VerifiedAt\" IS NOT NULL) AND (\"State\" <> 'Draft' OR \"VerifiedAt\" IS NULL)");
        });
        b.Entity<MailSettingsState>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<MailSettingsState>().Property(x => x.ActiveRevisionId).HasMaxLength(36);
        b.Entity<MailSettingsState>().Property(x => x.PreviousRevisionId).HasMaxLength(36);
        b.Entity<MailSettingsState>().Property(x => x.ChangedBy).HasMaxLength(450);
        b.Entity<MailSettingsState>().Property(x => x.Epoch).IsConcurrencyToken();
        b.Entity<MailSettingsState>().HasOne<MailSettingsRevision>().WithMany().HasForeignKey(x => x.ActiveRevisionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<MailSettingsState>().HasOne<MailSettingsRevision>().WithMany().HasForeignKey(x => x.PreviousRevisionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<MailSettingsState>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ChangedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<MailSettingsState>().ToTable("MailSettingsState", t => {
            t.HasCheckConstraint("CK_MailSettingsState_Id", "\"Id\" = 1");
            t.HasCheckConstraint("CK_MailSettingsState_Epoch", "\"Epoch\" > 0 AND \"ChangedAt\" >= 0");
            t.HasCheckConstraint("CK_MailSettingsState_Revisions", "\"PreviousRevisionId\" IS NULL OR (\"ActiveRevisionId\" IS NOT NULL AND \"PreviousRevisionId\" <> \"ActiveRevisionId\")");
        });
        b.Entity<UserProfile>().HasKey(x => x.UserId);
        b.Entity<UserProfile>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserProfile>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<UserProfile>().ToTable("UserProfiles", t => {
            t.HasCheckConstraint("CK_UserProfiles_SocialJson", "json_valid(\"SocialJson\")");
            t.HasCheckConstraint("CK_UserProfiles_Icon", "length(\"Icon\")<=64");
        });
        b.Entity<ProfileQuestion>().HasKey(x => x.Id);
        b.Entity<ProfileQuestion>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<ProfileQuestion>().HasIndex(x => new { x.SortOrder, x.Id });
        b.Entity<ProfileQuestion>().ToTable("ProfileQuestions", t => {
            t.HasCheckConstraint("CK_ProfileQuestions_Type", "\"Type\" IN ('Text','YesNo')");
            t.HasCheckConstraint("CK_ProfileQuestions_Text", "length(trim(\"Text\")) BETWEEN 1 AND 200");
            t.HasCheckConstraint("CK_ProfileQuestions_Enabled", "\"Enabled\" IN (0,1)");
            t.HasCheckConstraint("CK_ProfileQuestions_Order", "\"SortOrder\">=0 AND \"RowVersion\">=0");
        });
        b.Entity<ProfileAnswer>().HasKey(x => new { x.UserId, x.QuestionId });
        b.Entity<ProfileAnswer>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProfileAnswer>().HasOne<ProfileQuestion>().WithMany().HasForeignKey(x => x.QuestionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProfileAnswer>().ToTable("ProfileAnswers", t => t.HasCheckConstraint("CK_ProfileAnswers_Value", "length(\"Value\")<=1000"));
        b.Entity<ProfileQrCredential>().HasKey(x => x.UserId);
        b.Entity<ProfileQrCredential>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProfileQrCredential>().HasIndex(x => x.TokenHash).IsUnique();
        b.Entity<ProfileQrCredential>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<ProfileQrCredential>().ToTable("ProfileQrCredentials", t => {
            t.HasCheckConstraint("CK_ProfileQrCredentials_Hash", "length(\"TokenHash\")=64");
            t.HasCheckConstraint("CK_ProfileQrCredentials_Expiry", "\"ExpiresAt\">\"IssuedAt\" AND \"RowVersion\">0");
        });
        b.Entity<EventHeaderImage>().HasKey(x => x.EventId);
        b.Entity<EventHeaderImage>().HasOne<SessionEvent>().WithOne().HasForeignKey<EventHeaderImage>(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EventHeaderImage>().ToTable("EventHeaderImages", t => {
            t.HasCheckConstraint("CK_EventHeaderImages_Data", "length(\"Data\") BETWEEN 8 AND 1048576");
            t.HasCheckConstraint("CK_EventHeaderImages_Size", "\"Width\" BETWEEN 1 AND 1600 AND \"Height\" BETWEEN 1 AND 1600");
        });
        b.Entity<SessionEvent>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<SessionEvent>().Property(x => x.Icon).HasMaxLength(64).HasDefaultValue("");
        b.Entity<SessionEvent>().Property(x => x.DescriptionFormat).HasMaxLength(16).HasDefaultValue("text");
        b.Entity<SessionEvent>().Property(x => x.LocationUrl).HasMaxLength(2048).HasDefaultValue("");
        b.Entity<SessionEvent>().Property(x=>x.DefaultPrepSeconds).HasDefaultValue(600).HasSentinel(-1);
        b.Entity<SessionEvent>().ToTable("SessionEvents", t => t.HasCheckConstraint("CK_SessionEvents_PhaseKind", "\"PhaseKind\" IN ('Hidden','View')"));
        b.Entity<EventPhase>().ToTable("Phases", t => {
            t.HasCheckConstraint("CK_Phases_Kind", "\"Kind\" IN ('Hidden','View','Custom')");
            t.HasCheckConstraint("CK_Phases_MaxPicks", "\"MaxPicks\" >= -1");
            t.HasCheckConstraint("CK_Phases_Active", "\"IsActive\" IN (0,1) AND (\"IsActive\"=0 OR \"DeletedAt\" IS NULL)");
            t.HasCheckConstraint("CK_Phases_Default", "\"Kind\"='Custom' OR (\"MaxPicks\"=0 AND \"ActivateAt\" IS NULL AND \"DeactivateAt\" IS NULL AND \"DeletedAt\" IS NULL)");
        });
        b.Entity<EventPhase>().HasOne<SessionEvent>().WithMany(e => e.Phases).HasForeignKey(p => p.EventId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EventPhase>().HasIndex(p => p.EventId).IsUnique().HasFilter("\"IsActive\"=1");
        b.Entity<EventPhase>().HasIndex(p => new { p.EventId, p.Kind }).IsUnique().HasFilter("\"Kind\" IN ('Hidden','View')");
        b.Entity<PartPresetState>().ToTable("PartPresetStates", t => t.HasCheckConstraint("CK_PartPresetStates_Id", "\"Id\" = 1"));
        b.Entity<PartPresetState>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<PartPreset>().ToTable("PartPresets", t => {
            t.HasCheckConstraint("CK_PartPresets_Category", "\"Category\" IN ('Sing','Play')");
            t.HasCheckConstraint("CK_PartPresets_Name", "length(\"Name\") BETWEEN 1 AND 40");
        });
        b.Entity<PartPreset>().HasIndex(x=>x.NormalizedName).IsUnique().HasFilter("\"DeletedAt\" IS NULL");
        b.Entity<EventPresetSection>().HasKey(x=>x.Section);
        b.Entity<EventPresetSection>().Property(x=>x.Section).HasMaxLength(16);
        b.Entity<EventPresetSection>().Property(x=>x.RowVersion).IsConcurrencyToken();
        b.Entity<EventPresetSection>().ToTable("EventPresetSections",t=>{
            t.HasCheckConstraint("CK_EventPresetSections_Section","\"Section\" IN ('Phase','Timetable','Question')");
            t.HasCheckConstraint("CK_EventPresetSections_Body","json_valid(\"Body\") AND length(\"Body\") <= 65536");
            t.HasCheckConstraint("CK_EventPresetSections_Version","\"RowVersion\" >= 1");
        });
        b.Entity<EventPartDefinition>().ToTable("EventPartDefinitions", t => {
            t.HasCheckConstraint("CK_EventPartDefinitions_Category", "\"Category\" IN ('Sing','Play')");
            t.HasCheckConstraint("CK_EventPartDefinitions_Name", "length(\"Name\") BETWEEN 1 AND 40");
        });
        b.Entity<EventPartDefinition>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EventPartDefinition>().HasIndex(x=>new {x.EventId,x.NormalizedName}).IsUnique().HasFilter("\"DeletedAt\" IS NULL");
        b.Entity<EventQuestion>().ToTable("EventQuestions",t=> {
            t.HasCheckConstraint("CK_EventQuestions_Type","\"Type\" IN ('YesNo','Text')");
            t.HasCheckConstraint("CK_EventQuestions_Text","length(\"Text\") BETWEEN 1 AND 200");
            t.HasCheckConstraint("CK_EventQuestions_PublicText","\"PublicText\"=0 OR \"Type\"='Text'");
        });
        b.Entity<EventQuestion>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQuestion>().HasIndex(x=>new{x.EventId,x.SortOrder});
        b.Entity<EventCheckinItem>().ToTable("EventCheckinItems",t=>t.HasCheckConstraint("CK_EventCheckinItems_Text","length(\"Text\") BETWEEN 1 AND 200"));
        b.Entity<EventCheckinItem>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventCheckinItem>().HasIndex(x=>new{x.EventId,x.SortOrder});
        b.Entity<CheckinItemPreset>().ToTable("CheckinItemPresets",t=>t.HasCheckConstraint("CK_CheckinItemPresets_Text","length(\"Text\") BETWEEN 1 AND 200"));
        b.Entity<EventCheckinConfirmation>().HasKey(x=>new{x.EventId,x.UserId});
        b.Entity<EventCheckinConfirmation>().ToTable("EventCheckinConfirmations",t=>t.HasCheckConstraint("CK_EventCheckinConfirmations_Hash","length(\"ItemsHash\")=64"));
        b.Entity<EventCheckinConfirmation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventCheckinConfirmation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQuestionAnswer>().HasKey(x=>new{x.QuestionId,x.UserId});
        b.Entity<EventQuestionAnswer>().HasOne<EventQuestion>().WithMany().HasForeignKey(x=>x.QuestionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQuestionAnswer>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventQuestionAnswer>().ToTable("EventQuestionAnswers",t=>t.HasCheckConstraint("CK_EventQuestionAnswers_Value","\"Value\" IS NULL OR length(\"Value\") <= 2000"));
        b.Entity<ProfileImage>().HasKey(x => x.UserId);
        b.Entity<ProfileImage>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<ProfileImage>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<ProfileImage>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProfileImage>().ToTable("ProfileImages", t => {
            t.HasCheckConstraint("CK_ProfileImages_Data", "(length(\"Data\")=0 AND \"Width\"=0 AND \"Height\"=0) OR (length(\"Data\") BETWEEN 8 AND 1048576 AND \"Width\" BETWEEN 1 AND 512 AND \"Height\" BETWEEN 1 AND 512)");
            t.HasCheckConstraint("CK_ProfileImages_RowVersion", "\"RowVersion\">0");
        });
        b.Entity<SessionEvent>().ToTable("SessionEvents", t => t.HasCheckConstraint("CK_SessionEvents_DefaultPrep", "\"DefaultPrepSeconds\" >= 0"));
        b.Entity<SessionEvent>().ToTable("SessionEvents",t=>t.HasCheckConstraint("CK_SessionEvents_Capacity","\"Capacity\" IS NULL OR \"Capacity\" >= 0"));
        b.Entity<SongPart>().Property(x=>x.RowVersion).IsConcurrencyToken();
        b.Entity<SongPart>().ToTable("SongParts",t=>t.HasCheckConstraint("CK_SongParts_Version","\"RowVersion\" >= 0"));
        b.Entity<EventParticipantState>().HasKey(x=>new{x.EventId,x.UserId});
        b.Entity<EventParticipantState>().Property(x=>x.RowVersion).IsConcurrencyToken();
        b.Entity<EventParticipantState>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventParticipantState>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventSpectator>().HasKey(x=>new{x.EventId,x.UserId});
        b.Entity<EventSpectator>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventSpectator>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventSpectator>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.RegisteredBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventSlotLock>().HasKey(x=>x.SlotId);
        b.Entity<EventSlotLock>().HasIndex(x=>new{x.EventId,x.UserId});
        b.Entity<EventSlotLock>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventSlotLock>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventChangeNotice>().HasKey(x=>x.EventId);
        b.Entity<EventChangeNotice>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventChangeNotice>().ToTable("EventChangeNotices",t=>t.HasCheckConstraint("CK_EventChangeNotice_At","\"LastChangedAt\">0"));
        b.Entity<EventPhaseNotice>().HasKey(x=>x.EventId);
        b.Entity<EventPhaseNotice>().Property(x=>x.ObservedClass).HasMaxLength(16);
        b.Entity<EventPhaseNotice>().Property(x=>x.ObservedPhaseId).HasMaxLength(128);
        b.Entity<EventPhaseNotice>().Property(x=>x.PendingBaseClass).HasMaxLength(16);
        b.Entity<EventPhaseNotice>().Property(x=>x.PendingBasePhaseId).HasMaxLength(128);
        b.Entity<EventPhaseNotice>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventPhaseNotice>().ToTable("EventPhaseNotices",t=>
        {
            t.HasCheckConstraint("CK_EventPhaseNotice_Class","\"ObservedClass\" IN ('Hidden','Registration','Other')");
            t.HasCheckConstraint("CK_EventPhaseNotice_Pending","(\"PendingAt\" IS NULL AND \"PendingBaseClass\" IS NULL AND \"PendingBasePhaseId\" IS NULL) OR (\"PendingAt\">0 AND \"PendingBaseClass\" IN ('Hidden','Registration','Other'))");
            t.HasCheckConstraint("CK_EventPhaseNotice_At","\"UpdatedAt\">0");
        });
        b.Entity<RegistrationMailItem>().HasKey(x=>x.Id);
        b.Entity<RegistrationMailItem>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationMailItem>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationMailItem>().HasOne<RegistrationOperation>().WithMany().HasForeignKey(x=>x.OperationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationMailItem>().HasIndex(x=>new{x.Status,x.Due});
        b.Entity<RegistrationMailItem>().HasIndex(x=>new{x.EventId,x.UserId,x.Status});
        b.Entity<RegistrationMailItem>().ToTable("RegistrationMailItems",t=>
        {
            t.HasCheckConstraint("CK_RegistrationMailItems_Kind","\"Kind\" IN ('SpectatorConfirmed','SpectatorWaiting','SpectatorReleased','ReleaseRequested')");
            t.HasCheckConstraint("CK_RegistrationMailItems_Status","\"Status\" IN ('Pending','Sending','Sent','Failed','Cancelled')");
            t.HasCheckConstraint("CK_RegistrationMailItems_Attempts","\"Attempts\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_RegistrationMailItems_Claim","(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
            t.HasCheckConstraint("CK_RegistrationMailItems_Sent","(\"Status\"='Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\"<>'Sent' AND \"SentAt\" IS NULL)");
        });
        b.Entity<EventSpectatorWait>().HasKey(x=>new{x.EventId,x.UserId});
        b.Entity<EventSpectatorWait>().HasIndex(x=>new{x.EventId,x.Sequence}).IsUnique();
        b.Entity<EventSpectatorWait>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventSpectatorWait>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventSpectatorWait>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.RegisteredBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationOperation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.SubjectId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationOperation>().HasOne<EventPhase>().WithMany().HasForeignKey(x=>new{x.EventId,x.PhaseId}).HasPrincipalKey(x=>new{x.EventId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<RegistrationOperation>().ToTable("RegistrationOperations",t=> {
            t.HasCheckConstraint("CK_RegistrationOperations_Kind","\"Kind\" IN ('Register','Spectate','Answers','Release','RemoveSpectator')");
            t.HasCheckConstraint("CK_RegistrationOperations_Result","json_valid(\"ResultJson\")");
            t.HasCheckConstraint("CK_RegistrationOperations_Reason","length(\"Reason\") <= 500");
        });
        b.Entity<SessionEvent>().Property(x=>x.ClockFormat).HasDefaultValue("seconds");
        b.Entity<SessionEvent>().Property(x=>x.DurationFormat).HasDefaultValue("units");
        b.Entity<SessionEvent>().Property(x=>x.SongIcon).HasDefaultValue("🎵");
        b.Entity<SessionEvent>().Property(x=>x.RoundStarts).HasDefaultValue(true).HasSentinel(true);
        b.Entity<SessionEvent>().ToTable("SessionEvents",t=>t.HasCheckConstraint("CK_SessionEvents_TimeDisplay", "\"RoundStarts\" IN (0,1) AND \"ClockFormat\" IN ('seconds','minutes') AND \"DurationFormat\" IN ('units','colon') AND \"SongIcon\" IN ('🎵','💿','🎤')"));
        b.Entity<EventProgressState>().HasKey(x=>x.EventId);
        b.Entity<EventProgressState>().Property(x=>x.RowVersion).IsConcurrencyToken();
        b.Entity<EventProgressState>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventProgressState>().ToTable("EventProgressStates",t=>t.HasCheckConstraint("CK_ProgressState", "\"RowVersion\">=0 AND \"SourceVersion\">=0 AND json_valid(\"PlanJson\")"));
        b.Entity<ProgressOperation>().HasAlternateKey(x=>new{x.EventId,x.Id});
        b.Entity<ProgressOperation>().HasOne<EventProgressState>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProgressOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProgressOperation>().ToTable("ProgressOperations",t=>t.HasCheckConstraint("CK_ProgressOperation", "\"Kind\" IN ('Record','Estimate') AND json_valid(\"ResultJson\")"));
        b.Entity<ProgressMark>().HasKey(x=>new{x.EventId,x.PartId,x.Point});
        b.Entity<ProgressMark>().HasOne<EventProgressState>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProgressMark>().HasOne<ProgressOperation>().WithMany().HasForeignKey(x=>new{x.EventId,x.OperationId}).HasPrincipalKey(x=>new{x.EventId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProgressMark>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProgressMark>().ToTable("ProgressMarks",t=>t.HasCheckConstraint("CK_ProgressMark_Point", "\"Point\" IN ('PrepStart','Start','End')"));
        b.Entity<ProgressEstimate>().HasKey(x=>new{x.EventId,x.PartId});
        b.Entity<ProgressEstimate>().HasOne<EventProgressState>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ProgressEstimate>().ToTable("ProgressEstimates",t=>t.HasCheckConstraint("CK_ProgressEstimate", "(\"PrepSeconds\" IS NULL OR \"PrepSeconds\">=0) AND (\"DurationSeconds\" IS NULL OR \"DurationSeconds\">=0)"));
        b.Entity<TimePart>().HasAlternateKey(x=>new{x.EventId,x.Id});
        b.Entity<EventShorteningPolicy>().HasKey(x=>new{x.EventId,x.PartId,x.Scope});
        b.Entity<EventShorteningPolicy>().HasOne<TimePart>().WithMany().HasForeignKey(x=>new{x.EventId,x.PartId}).HasPrincipalKey(x=>new{x.EventId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventShorteningPolicy>().ToTable("EventShorteningPolicies",t=>t.HasCheckConstraint("CK_ShorteningPolicy", "\"Scope\" IN ('Plan','Live') AND \"MinPrepSeconds\">=0 AND \"MinDurationSeconds\">=0 AND \"AllowPrep\" IN (0,1) AND \"AllowDuration\" IN (0,1)"));
        b.Entity<ShorteningOperation>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ShorteningOperation>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ShorteningOperation>().ToTable("ShorteningOperations",t=>t.HasCheckConstraint("CK_ShorteningOperation", "\"Kind\" IN ('Policy','Approve') AND json_valid(\"ResultJson\")"));
        b.Entity<TimePart>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<TimePart>().HasOne<Song>().WithMany().HasForeignKey(x=>new{x.EventId,x.SongId}).HasPrincipalKey(x=>new{x.EventId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<TimePart>().HasIndex(x=>x.SongId).IsUnique().HasFilter("\"SongId\" IS NOT NULL");
        b.Entity<TimePart>().HasIndex(x=>new{x.EventId,x.SortOrder});
        b.Entity<TimePart>().ToTable("TimeParts",t=>{
            t.HasCheckConstraint("CK_TimeParts_Kind", "(\"Kind\"='Song' AND \"SongId\" IS NOT NULL AND \"Name\"='' AND \"DurationSeconds\"=0) OR (\"Kind\"='Transition' AND \"SongId\" IS NULL AND length(\"Name\") BETWEEN 1 AND 200 AND \"DurationSeconds\">=0 AND \"Icon\" IS NULL)");
            t.HasCheckConstraint("CK_TimeParts_Icon", "\"Icon\" IS NULL OR \"Icon\" IN ('🎵','💿','🎤')");
        });
        b.Entity<Song>().HasAlternateKey(x=>new{x.EventId,x.Id});
        b.Entity<EventPartDefinition>().HasAlternateKey(x=>new{x.EventId,x.Id});
        b.Entity<EventPhase>().HasAlternateKey(x=>new{x.EventId,x.Id});
        b.Entity<Song>().HasOne<SessionEvent>().WithMany().HasForeignKey(x=>x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Song>().ToTable("Songs", t=> {
            t.HasCheckConstraint("CK_Songs_Title", "length(\"Title\") BETWEEN 1 AND 200");
            t.HasCheckConstraint("CK_Songs_Artist", "length(\"Artist\") <= 200");
            t.HasCheckConstraint("CK_Songs_Seconds", "\"PerformanceSeconds\" >= 1 AND (\"PrepSeconds\" IS NULL OR \"PrepSeconds\" >= 0)");
        });
        b.Entity<Song>().HasIndex(x=>new{x.EventId,x.SortOrder});
        b.Entity<SongPart>().HasOne<Song>().WithMany().HasForeignKey(x=>new{x.EventId,x.SongId}).HasPrincipalKey(x=>new{x.EventId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SongPart>().HasOne<EventPartDefinition>().WithMany().HasForeignKey(x=>new{x.EventId,x.PartDefinitionId}).HasPrincipalKey(x=>new{x.EventId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SongPart>().HasOne<EventPhase>().WithMany().HasForeignKey(x=>new{x.EventId,x.PhaseId}).HasPrincipalKey(x=>new{x.EventId,x.Id}).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SongPart>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x=>x.AssignedUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SongPart>().ToTable("SongParts",t=>t.HasCheckConstraint("CK_SongParts_Assignment","(\"AssignedUserId\" IS NULL AND \"PhaseId\" IS NULL) OR (\"AssignedUserId\" IS NOT NULL AND \"PhaseId\" IS NOT NULL)"));
        b.Entity<EventAdmin>().HasKey(x => new { x.EventId, x.UserId });
        b.Entity<EventAdmin>().HasOne<SessionEvent>().WithMany(x => x.Admins).HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EventAdmin>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Invitation>().Property(i => i.Purpose).HasMaxLength(500);
        b.Entity<Invitation>().Property(i => i.IssuanceSource).HasMaxLength(32);
        b.Entity<Invitation>().HasIndex(i => i.TokenHash).IsUnique();
        b.Entity<Invitation>().HasIndex(i => i.RequestId).IsUnique()
            .HasFilter("\"RequestId\" IS NOT NULL");
        b.Entity<InvitationRequest>().Property(r => r.DecisionComment).HasMaxLength(500);
        b.Entity<EmailTicket>().HasIndex(t => t.Hash).IsUnique();
        b.Entity<PushDevice>().HasIndex(d => d.Endpoint).IsUnique();
        b.Entity<PushDevice>().Property(d => d.AccountDeviceId).HasMaxLength(64);
        b.Entity<Participation>().HasIndex(p => new { p.EventId, p.UserId }).IsUnique();
        b.Entity<PasskeyAddition>().HasIndex(p => p.EmailTokenHash).IsUnique();
        b.Entity<PasskeyAddition>().HasIndex(p => new { p.UserId, p.SessionHash })
            .IsUnique().HasFilter("\"Cancelled\" = 0 AND \"CompletedAt\" IS NULL");
        b.Entity<PasskeyDeletionProof>().Property(p => p.Id).HasMaxLength(32);
        b.Entity<PasskeyDeletionProof>().Property(p => p.UserId).HasMaxLength(450);
        b.Entity<PasskeyDeletionProof>().Property(p => p.CredentialHash).HasMaxLength(64);
        b.Entity<PasskeyDeletionProof>().Property(p => p.SessionHash).HasMaxLength(64);
        b.Entity<PasskeyDeletionProof>().Property(p => p.ChallengeHash).HasMaxLength(64);
        b.Entity<PasskeyDeletionProof>().Property(p => p.EmailTokenHash).HasMaxLength(64);
        b.Entity<PasskeyDeletionProof>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PasskeyDeletionProof>().HasIndex(p => new { p.UserId, p.SessionHash })
            .HasFilter("\"ConsumedAt\" IS NULL");
        b.Entity<PasskeyDeletionProof>().ToTable("PasskeyDeletionProofs", t =>
        {
            t.HasCheckConstraint("CK_PasskeyDeletionProof_Hashes",
                "length(\"CredentialHash\")=64 AND length(\"SessionHash\")=64 AND length(\"SecurityStamp\")>0 AND (\"ChallengeHash\" IS NULL OR length(\"ChallengeHash\")=64)");
            t.HasCheckConstraint("CK_PasskeyDeletionProof_Time",
                "\"CreatedAt\">=0 AND \"ExpiresAt\">\"CreatedAt\" AND (\"VerifiedAt\" IS NULL OR (\"VerifiedAt\">=\"CreatedAt\" AND \"VerifiedAt\"<\"ExpiresAt\")) AND (\"ConsumedAt\" IS NULL OR \"ConsumedAt\">=\"CreatedAt\")");
            t.HasCheckConstraint("CK_PasskeyDeletionProof_State",
                "\"ConsumedAt\" IS NOT NULL OR (\"VerifiedAt\" IS NULL AND \"ChallengeHash\" IS NOT NULL) OR (\"VerifiedAt\" IS NOT NULL AND \"ChallengeHash\" IS NULL)");
        });
        b.Entity<ThemeCatalogEntry>().HasKey(x => x.Id);
        b.Entity<ThemeCatalogEntry>().Property(x => x.Id).HasMaxLength(64);
        b.Entity<ThemeCatalogEntry>().Property(x => x.Name).HasMaxLength(30);
        b.Entity<ThemeCatalogEntry>().Property(x => x.Accent).HasMaxLength(7);
        b.Entity<ThemeCatalogEntry>().Property(x => x.Background).HasMaxLength(7);
        b.Entity<ThemeCatalogEntry>().Property(x => x.Surface).HasMaxLength(7);
        b.Entity<ThemeCatalogEntry>().Property(x => x.Text).HasMaxLength(7);
        b.Entity<ThemeCatalogEntry>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<ThemeCatalogEntry>().ToTable("ThemeCatalogEntries", t => {
            t.HasCheckConstraint("CK_ThemeCatalog_Id", "length(\"Id\") BETWEEN 1 AND 64 AND \"Id\" NOT GLOB '*[^a-z0-9-]*' AND \"Id\" NOT GLOB '-*' AND \"Id\" NOT GLOB '*-' AND \"Id\" NOT GLOB '*--*'");
            t.HasCheckConstraint("CK_ThemeCatalog_Name", "length(\"Name\") BETWEEN 1 AND 30 AND length(trim(\"Name\")) >= 1");
            t.HasCheckConstraint("CK_ThemeCatalog_Colors", "length(\"Accent\")=7 AND \"Accent\" GLOB '#[0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F]' AND length(\"Background\")=7 AND \"Background\" GLOB '#[0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F]' AND length(\"Surface\")=7 AND \"Surface\" GLOB '#[0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F]' AND length(\"Text\")=7 AND \"Text\" GLOB '#[0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F][0-9A-F]'");
            t.HasCheckConstraint("CK_ThemeCatalog_FlagsAndVersion", "\"BuiltIn\" IN (0,1) AND \"RowVersion\">=0");
        });
        b.Entity<UserThemePreference>().HasKey(x => x.UserId);
        b.Entity<UserThemePreference>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<UserThemePreference>().Property(x => x.ThemeId).HasMaxLength(64);
        b.Entity<UserThemePreference>().Property(x => x.TableDensity).HasMaxLength(16);
        b.Entity<UserThemePreference>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<UserThemePreference>().Property(x => x.CustomCssEnabled).HasDefaultValue(false);
        b.Entity<UserThemePreference>().HasOne<ApplicationUser>().WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserThemePreference>().HasOne<ThemeCatalogEntry>().WithMany()
            .HasForeignKey(x => x.ThemeId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<UserThemePreference>().HasIndex(x => x.ThemeId);
        b.Entity<UserThemePreference>().ToTable("UserThemePreferences", t => {
            t.HasCheckConstraint("CK_UserThemePreferences_Mode", "\"Mode\" IS NULL OR \"Mode\" IN (0,1,2)");
            t.HasCheckConstraint("CK_UserThemePreferences_Style", "\"Style\" IS NULL OR \"Style\" IN (0,1,2,3)");
            t.HasCheckConstraint("CK_UserThemePreferences_CustomCss", "\"CustomCssEnabled\" IN (0,1) AND (\"CustomCss\" IS NULL OR length(\"CustomCss\")<=16384)");
            t.HasCheckConstraint("CK_UserThemePreferences_RowVersion", "\"RowVersion\">=0");
        });
        b.Entity<EventThemePreference>().HasKey(x => x.EventId);
        b.Entity<EventThemePreference>().Property(x => x.EventId).HasMaxLength(450);
        b.Entity<EventThemePreference>().Property(x => x.ThemeId).HasMaxLength(64);
        b.Entity<EventThemePreference>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<EventThemePreference>().HasOne<SessionEvent>().WithMany()
            .HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventThemePreference>().HasOne<ThemeCatalogEntry>().WithMany()
            .HasForeignKey(x => x.ThemeId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<EventThemePreference>().HasIndex(x => x.ThemeId);
        b.Entity<EventThemePreference>().ToTable("EventThemePreferences", t => {
            t.HasCheckConstraint("CK_EventThemePreferences_Mode", "\"Mode\" IS NULL OR \"Mode\" IN (0,1,2)");
            t.HasCheckConstraint("CK_EventThemePreferences_RowVersion", "\"RowVersion\">=0");
        });
        b.Entity<SiteThemePreference>().HasKey(x => x.Id);
        b.Entity<SiteThemePreference>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<SiteThemePreference>().Property(x => x.ThemeId).HasMaxLength(64);
        b.Entity<SiteThemePreference>().Property(x => x.RowVersion).IsConcurrencyToken();
        b.Entity<SiteThemePreference>().Property(x => x.CustomCssEnabled).HasDefaultValue(false);
        b.Entity<SiteThemePreference>().HasOne<ThemeCatalogEntry>().WithMany()
            .HasForeignKey(x => x.ThemeId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SiteThemePreference>().HasIndex(x => x.ThemeId);
        b.Entity<SiteThemePreference>().ToTable("SiteThemePreferences", t => {
            t.HasCheckConstraint("CK_SiteThemePreferences_Id", "\"Id\"=1");
            t.HasCheckConstraint("CK_SiteThemePreferences_Mode", "\"Mode\" IS NULL OR \"Mode\" IN (0,1,2)");
            t.HasCheckConstraint("CK_SiteThemePreferences_Style", "\"Style\" IS NULL OR \"Style\" IN (0,1,2,3)");
            t.HasCheckConstraint("CK_SiteThemePreferences_CustomCss", "\"CustomCssEnabled\" IN (0,1) AND (\"CustomCss\" IS NULL OR length(\"CustomCss\")<=16384)");
            t.HasCheckConstraint("CK_SiteThemePreferences_RowVersion", "\"RowVersion\">=0");
        });
        // アカウント削除。申請は本人1人につき確認待ち1件まで。利用者の行は履歴の参照先として残す（Restrict）。
        b.Entity<AccountDeletionRequest>().HasKey(x => x.Id);
        b.Entity<AccountDeletionRequest>().Property(x => x.Id).HasMaxLength(36);
        b.Entity<AccountDeletionRequest>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<AccountDeletionRequest>().Property(x => x.Status).HasMaxLength(16);
        b.Entity<AccountDeletionRequest>().Property(x => x.DecidedBy).HasMaxLength(450);
        b.Entity<AccountDeletionRequest>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AccountDeletionRequest>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.DecidedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AccountDeletionRequest>().HasIndex(x => x.UserId).IsUnique().HasFilter("\"Status\"='Pending'");
        b.Entity<AccountDeletionRequest>().HasIndex(x => new { x.Status, x.CreatedAt });
        b.Entity<AccountDeletionRequest>().ToTable("AccountDeletionRequests", t =>
        {
            t.HasCheckConstraint("CK_AccountDeletionRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
            t.HasCheckConstraint("CK_AccountDeletionRequest_Decision",
                "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Reason\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Reason\"='')");
            t.HasCheckConstraint("CK_AccountDeletionRequest_At", "\"CreatedAt\">0");
        });
        b.Entity<DeletedAccount>().HasKey(x => x.UserId);
        b.Entity<DeletedAccount>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<DeletedAccount>().Property(x => x.RecoveryKeyHash).HasMaxLength(64);
        b.Entity<DeletedAccount>().Property(x => x.RequestId).HasMaxLength(36);
        b.Entity<DeletedAccount>().Property(x => x.RecoveredToUserId).HasMaxLength(450);
        b.Entity<DeletedAccount>().HasOne<ApplicationUser>().WithOne().HasForeignKey<DeletedAccount>(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DeletedAccount>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RecoveredToUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DeletedAccount>().HasOne<AccountDeletionRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<DeletedAccount>().HasIndex(x => x.RecoveryKeyHash).IsUnique();
        b.Entity<DeletedAccount>().HasIndex(x => x.RequestId).IsUnique();
        b.Entity<DeletedAccount>().ToTable("DeletedAccounts", t =>
        {
            t.HasCheckConstraint("CK_DeletedAccount_Hash", "length(\"RecoveryKeyHash\")=64");
            t.HasCheckConstraint("CK_DeletedAccount_Recovery", "(\"RecoveredAt\" IS NULL AND \"RecoveredToUserId\" IS NULL) OR (\"RecoveredAt\">0 AND \"RecoveredToUserId\" IS NOT NULL)");
            t.HasCheckConstraint("CK_DeletedAccount_At", "\"DeletedAt\">0");
        });

        b.Entity<AccountRecoveryRequest>().HasKey(x => x.Id);
        b.Entity<AccountRecoveryRequest>().Property(x => x.Id).HasMaxLength(36);
        b.Entity<AccountRecoveryRequest>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<AccountRecoveryRequest>().Property(x => x.DeletedUserId).HasMaxLength(450);
        b.Entity<AccountRecoveryRequest>().Property(x => x.Status).HasMaxLength(16);
        b.Entity<AccountRecoveryRequest>().Property(x => x.DecidedBy).HasMaxLength(450);
        b.Entity<AccountRecoveryRequest>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AccountRecoveryRequest>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.DeletedUserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AccountRecoveryRequest>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.DecidedBy).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AccountRecoveryRequest>().HasIndex(x => x.UserId).IsUnique().HasFilter("\"Status\"='Pending'");
        b.Entity<AccountRecoveryRequest>().HasIndex(x => x.DeletedUserId).IsUnique().HasFilter("\"Status\"='Pending'");
        b.Entity<AccountRecoveryRequest>().HasIndex(x => new { x.Status, x.CreatedAt });
        b.Entity<AccountRecoveryRequest>().ToTable("AccountRecoveryRequests", t =>
        {
            t.HasCheckConstraint("CK_AccountRecoveryRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
            t.HasCheckConstraint("CK_AccountRecoveryRequest_Decision",
                "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Explanation\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Explanation\"='')");
            t.HasCheckConstraint("CK_AccountRecoveryRequest_At", "\"CreatedAt\">0 AND \"UserId\"<>\"DeletedUserId\"");
        });

        // 管理者向け通知の受け取り方法の設定と配信記録。利用者の行は残す（Restrict）。受信箱のメッセージには外部キーを張らない（保持期間の削除と独立）。
        b.Entity<AdminNotificationPreference>().HasKey(x => new { x.UserId, x.Kind });
        b.Entity<AdminNotificationPreference>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<AdminNotificationPreference>().Property(x => x.Kind).HasMaxLength(48);
        b.Entity<AdminNotificationPreference>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AdminNotificationPreference>().ToTable("AdminNotificationPreferences", t =>
        {
            t.HasCheckConstraint("CK_AdminNotificationPreference_Kind", "length(\"Kind\") BETWEEN 1 AND 48");
            t.HasCheckConstraint("CK_AdminNotificationPreference_Version", "\"Version\">=1 AND \"ChangedAt\">=0");
        });
        b.Entity<AdminNotificationDelivery>().HasKey(x => new { x.MessageId, x.Channel });
        b.Entity<AdminNotificationDelivery>().Property(x => x.MessageId).HasMaxLength(64);
        b.Entity<AdminNotificationDelivery>().Property(x => x.Channel).HasMaxLength(8);
        b.Entity<AdminNotificationDelivery>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<AdminNotificationDelivery>().Property(x => x.Kind).HasMaxLength(48);
        b.Entity<AdminNotificationDelivery>().Property(x => x.Status).HasMaxLength(16);
        b.Entity<AdminNotificationDelivery>().Property(x => x.Claim).HasMaxLength(32);
        b.Entity<AdminNotificationDelivery>().Property(x => x.Error).HasMaxLength(32);
        b.Entity<AdminNotificationDelivery>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AdminNotificationDelivery>().HasIndex(x => new { x.Status, x.Due });
        b.Entity<AdminNotificationDelivery>().ToTable("AdminNotificationDeliveries", t =>
        {
            t.HasCheckConstraint("CK_AdminNotificationDelivery_Channel", "\"Channel\" IN ('Mail','Push')");
            t.HasCheckConstraint("CK_AdminNotificationDelivery_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
            t.HasCheckConstraint("CK_AdminNotificationDelivery_Attempts", "\"Attempts\">=0");
            t.HasCheckConstraint("CK_AdminNotificationDelivery_Times", "\"Due\">=0 AND \"Expires\">0");
            t.HasCheckConstraint("CK_AdminNotificationDelivery_Claim", "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
        });

        b.Entity<AccountDeletionMail>().HasKey(x => x.RequestId);
        b.Entity<AccountDeletionMail>().Property(x => x.RequestId).HasMaxLength(64);
        b.Entity<AccountDeletionMail>().Property(x => x.ProtectedPayload).HasMaxLength(2048);
        b.Entity<AccountDeletionMail>().Property(x => x.Status).HasMaxLength(16);
        b.Entity<AccountDeletionMail>().Property(x => x.Claim).HasMaxLength(32);
        b.Entity<AccountDeletionMail>().Property(x => x.Error).HasMaxLength(32);
        b.Entity<AccountDeletionMail>().HasIndex(x => new { x.Status, x.Due });
        b.Entity<AccountDeletionMail>().ToTable("AccountDeletionMails", t =>
        {
            t.HasCheckConstraint("CK_AccountDeletionMail_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
            t.HasCheckConstraint("CK_AccountDeletionMail_Attempts", "\"Attempts\">=0");
            t.HasCheckConstraint("CK_AccountDeletionMail_Times", "\"Due\">=0 AND \"Expires\">0");
            t.HasCheckConstraint("CK_AccountDeletionMail_Payload", "length(\"ProtectedPayload\") BETWEEN 1 AND 2048");
            t.HasCheckConstraint("CK_AccountDeletionMail_Claim", "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
        });
        b.Entity<NoticeDelivery>().HasKey(x => new { x.MessageId, x.Channel });
        b.Entity<NoticeDelivery>().Property(x => x.MessageId).HasMaxLength(64);
        b.Entity<NoticeDelivery>().Property(x => x.Channel).HasMaxLength(8);
        b.Entity<NoticeDelivery>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<NoticeDelivery>().Property(x => x.Kind).HasMaxLength(48);
        b.Entity<NoticeDelivery>().Property(x => x.Status).HasMaxLength(16);
        b.Entity<NoticeDelivery>().Property(x => x.Claim).HasMaxLength(32);
        b.Entity<NoticeDelivery>().Property(x => x.Error).HasMaxLength(32);
        b.Entity<NoticeDelivery>().Property(x => x.ExcludeSessionHash).HasMaxLength(64);
        b.Entity<NoticeDelivery>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<NoticeDelivery>().HasIndex(x => new { x.Status, x.Due });
        b.Entity<NoticeDelivery>().ToTable("NoticeDeliveries", t =>
        {
            t.HasCheckConstraint("CK_NoticeDelivery_Channel", "\"Channel\" IN ('Mail','Push')");
            t.HasCheckConstraint("CK_NoticeDelivery_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
            t.HasCheckConstraint("CK_NoticeDelivery_Attempts", "\"Attempts\">=0");
            t.HasCheckConstraint("CK_NoticeDelivery_Times", "\"Due\">=0 AND \"Expires\">0");
            t.HasCheckConstraint("CK_NoticeDelivery_Kind", "length(\"Kind\") BETWEEN 1 AND 48");
            t.HasCheckConstraint("CK_NoticeDelivery_Exclude", "\"ExcludeSessionHash\" IS NULL OR length(\"ExcludeSessionHash\") BETWEEN 1 AND 64");
            t.HasCheckConstraint("CK_NoticeDelivery_Claim", "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
        });

        // 本人による登録の取り消しの申請。イベント・利用者の行は残す（Restrict）。確認待ちは本人×イベント×対象で1件まで。
        b.Entity<SelfReleaseRequest>().HasKey(x => x.Id);
        b.Entity<SelfReleaseRequest>().Property(x => x.Id).HasMaxLength(64);
        b.Entity<SelfReleaseRequest>().Property(x => x.EventId).HasMaxLength(64);
        b.Entity<SelfReleaseRequest>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<SelfReleaseRequest>().Property(x => x.Target).HasMaxLength(128);
        b.Entity<SelfReleaseRequest>().Property(x => x.Reason).HasMaxLength(500);
        b.Entity<SelfReleaseRequest>().Property(x => x.Status).HasMaxLength(16);
        b.Entity<SelfReleaseRequest>().Property(x => x.DecidedBy).HasMaxLength(450);
        b.Entity<SelfReleaseRequest>().HasOne<SessionEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SelfReleaseRequest>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<SelfReleaseRequest>().HasIndex(x => new { x.EventId, x.Status });
        b.Entity<SelfReleaseRequest>().HasIndex(x => new { x.EventId, x.UserId, x.Target }).IsUnique().HasFilter("\"Status\"='Pending'");
        b.Entity<SelfReleaseRequest>().ToTable("SelfReleaseRequests", t =>
        {
            t.HasCheckConstraint("CK_SelfReleaseRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
            t.HasCheckConstraint("CK_SelfReleaseRequest_Reason",
                "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Reason\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Reason\"='')");
            t.HasCheckConstraint("CK_SelfReleaseRequest_At", "\"CreatedAt\">0 AND length(\"Target\")>0");
        });

        b.Entity<PartExceptionRequest>().HasKey(x => x.Id);
        b.Entity<PartExceptionRequest>().Property(x => x.Id).HasMaxLength(64);
        b.Entity<PartExceptionRequest>().Property(x => x.EventId).HasMaxLength(64);
        b.Entity<PartExceptionRequest>().Property(x => x.UserId).HasMaxLength(450);
        b.Entity<PartExceptionRequest>().Property(x => x.SlotId).HasMaxLength(128);
        b.Entity<PartExceptionRequest>().Property(x => x.Reason).HasMaxLength(500);
        b.Entity<PartExceptionRequest>().Property(x => x.Status).HasMaxLength(16);
        b.Entity<PartExceptionRequest>().Property(x => x.DecidedBy).HasMaxLength(450);
        b.Entity<PartExceptionRequest>().HasOne<SessionEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PartExceptionRequest>().HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<PartExceptionRequest>().HasIndex(x => new { x.EventId, x.Status });
        b.Entity<PartExceptionRequest>().HasIndex(x => new { x.EventId, x.UserId, x.SlotId }).IsUnique().HasFilter("\"Status\"='Pending'");
        b.Entity<PartExceptionRequest>().ToTable("PartExceptionRequests", t =>
        {
            t.HasCheckConstraint("CK_PartExceptionRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
            t.HasCheckConstraint("CK_PartExceptionRequest_Reason",
                "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Reason\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Reason\"='')");
            t.HasCheckConstraint("CK_PartExceptionRequest_At", "\"CreatedAt\">0 AND length(\"SlotId\")>0");
        });

        b.Entity<ApprovalRecord>().HasKey(x => x.Id);
        b.Entity<ApprovalRecord>().Property(x => x.Id).HasMaxLength(64);
        b.Entity<ApprovalRecord>().Property(x => x.Kind).HasMaxLength(32);
        b.Entity<ApprovalRecord>().Property(x => x.RequestId).HasMaxLength(64);
        b.Entity<ApprovalRecord>().Property(x => x.EventId).HasMaxLength(64);
        b.Entity<ApprovalRecord>().Property(x => x.ApplicantId).HasMaxLength(450);
        b.Entity<ApprovalRecord>().Property(x => x.ReviewerId).HasMaxLength(450);
        b.Entity<ApprovalRecord>().Property(x => x.Result).HasMaxLength(16);
        b.Entity<ApprovalRecord>().Property(x => x.Summary).HasMaxLength(200);
        b.Entity<ApprovalRecord>().Property(x => x.ApplicantReason).HasMaxLength(500);
        b.Entity<ApprovalRecord>().Property(x => x.DecisionReason).HasMaxLength(500);
        b.Entity<ApprovalRecord>().HasIndex(x => new { x.Kind, x.RequestId }).IsUnique();
        b.Entity<ApprovalRecord>().HasIndex(x => x.DecidedAt);
        b.Entity<ApprovalRecord>().HasIndex(x => x.ApplicantId);
        b.Entity<ApprovalRecord>().ToTable("ApprovalRecords", t =>
        {
            t.HasCheckConstraint("CK_ApprovalRecord_Kind", "\"Kind\" IN ('AccountDeletion','AccountRecovery','InvitationRequest','SelfRelease','PartException')");
            t.HasCheckConstraint("CK_ApprovalRecord_Result", "\"Result\" IN ('Approved','Rejected')");
            t.HasCheckConstraint("CK_ApprovalRecord_Text",
                "length(\"Summary\") BETWEEN 1 AND 200 AND (\"ApplicantReason\" IS NULL OR length(\"ApplicantReason\") BETWEEN 1 AND 500) AND (\"DecisionReason\" IS NULL OR length(\"DecisionReason\") BETWEEN 1 AND 500)");
            t.HasCheckConstraint("CK_ApprovalRecord_At", "\"RequestedAt\">0 AND \"DecidedAt\">=\"RequestedAt\"");
        });
    }
}

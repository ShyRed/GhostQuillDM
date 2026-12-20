using System.Text.Json;
using System.Text.Json.Serialization;
using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Diagnostics;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using GhostQuillDM.Turns;

namespace GhostQuillDM;

/// <summary>Source-generated JSON metadata for every type the HTTP API reads or writes (camelCase).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(ChangePasswordRequest))]
[JsonSerializable(typeof(LanguageRequest))]
[JsonSerializable(typeof(RegistrationInfo))]
[JsonSerializable(typeof(MeResponse))]
[JsonSerializable(typeof(List<UserSummary>))]
[JsonSerializable(typeof(SetAdminRequest))]
[JsonSerializable(typeof(TemporaryPasswordResponse))]
[JsonSerializable(typeof(ServerSettings))]
[JsonSerializable(typeof(ServerSettingsInput))]
[JsonSerializable(typeof(Provider))]
[JsonSerializable(typeof(List<Provider>))]
[JsonSerializable(typeof(ProviderInput))]
[JsonSerializable(typeof(StreamEvent))]
[JsonSerializable(typeof(JsonTestReply))]
[JsonSerializable(typeof(JsonTestResponse))]
[JsonSerializable(typeof(CallLogPage))]
[JsonSerializable(typeof(CallDetail))]
[JsonSerializable(typeof(UsageTotals))]
[JsonSerializable(typeof(ProviderUsageReport))]
[JsonSerializable(typeof(SystemReport))]
[JsonSerializable(typeof(CreateAdventureRequest))]
[JsonSerializable(typeof(AdventureSettingsInput))]
[JsonSerializable(typeof(AdventureResponse))]
[JsonSerializable(typeof(List<AdventureListItem>))]
[JsonSerializable(typeof(JoinByCodeRequest))]
[JsonSerializable(typeof(ProviderChangeRequest))]
[JsonSerializable(typeof(JoinResponse))]
[JsonSerializable(typeof(InviteCodeResponse))]
[JsonSerializable(typeof(List<ProviderChoice>))]
[JsonSerializable(typeof(List<AdminAdventureItem>))]
[JsonSerializable(typeof(OocMessage))]
[JsonSerializable(typeof(OocMessageRequest))]
[JsonSerializable(typeof(OocPostResponse))]
[JsonSerializable(typeof(CreateCharacterRequest))]
[JsonSerializable(typeof(UpdateCharacterRequest))]
[JsonSerializable(typeof(ReplaceAttributesRequest))]
[JsonSerializable(typeof(CharacterSheetResponse))]
[JsonSerializable(typeof(List<CharacterSheetResponse>))]
[JsonSerializable(typeof(AdventureStateEvent))]
[JsonSerializable(typeof(DmTurnEvent))]
[JsonSerializable(typeof(DmTurnLive))]
[JsonSerializable(typeof(BibleResponse))]
[JsonSerializable(typeof(BibleUpdateRequest))]
[JsonSerializable(typeof(ActionRequest))]
[JsonSerializable(typeof(ForceTurnRequest))]
[JsonSerializable(typeof(CondensedRequest))]
[JsonSerializable(typeof(CondensedRoundResponse))]
[JsonSerializable(typeof(RoundResponse))]
[JsonSerializable(typeof(ActionSubmittedEvent))]
[JsonSerializable(typeof(DmTurnStartedEvent))]
[JsonSerializable(typeof(DmTurnFailedEvent))]
[JsonSerializable(typeof(DmTurnRegeneratingEvent))]
[JsonSerializable(typeof(DmTurnFinalEvent))]
[JsonSerializable(typeof(DmTurnRetryingEvent))]
[JsonSerializable(typeof(RegenerateRequest))]
[JsonSerializable(typeof(TurnEditRequest))]
[JsonSerializable(typeof(List<MechanicalTag>))]
[JsonSerializable(typeof(MechanicsAppliedEvent))]
[JsonSerializable(typeof(RollRequest))]
[JsonSerializable(typeof(BackupInfo))]
[JsonSerializable(typeof(List<BackupInfo>))]
[JsonSerializable(typeof(AdventureMemoryResponse))]
[JsonSerializable(typeof(MemoryRebuildRequest))]
[JsonSerializable(typeof(MemoryRebuildResponse))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

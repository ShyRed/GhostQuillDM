using System.Text.Json;
using System.Text.Json.Serialization;
using GhostQuillDM.Accounts;
using GhostQuillDM.Diagnostics;
using GhostQuillDM.Llm;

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
[JsonSerializable(typeof(Provider))]
[JsonSerializable(typeof(List<Provider>))]
[JsonSerializable(typeof(ProviderInput))]
[JsonSerializable(typeof(StreamEvent))]
[JsonSerializable(typeof(SystemReport))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

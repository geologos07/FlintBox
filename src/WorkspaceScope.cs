// SPDX-License-Identifier: MPL-2.0
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FlintBox;

internal static class WorkspaceScope
{
    internal static string For(Profile profile,string edition)
    {
        var key=profile.VerifiedHostKey??profile.PinnedHostKey??profile.SessionHostKey;
        var endpoint=string.IsNullOrWhiteSpace(key) ? "address:"+profile.Address : "ssh:"+key;
        var identity=JsonSerializer.SerializeToUtf8Bytes(new[]{"FlintBox.Scope.v1",edition,
            profile.Name,profile.Login,profile.Port.ToString(CultureInfo.InvariantCulture),endpoint});
        return Convert.ToHexString(SHA256.HashData(identity));
    }

    internal static void CheckOffline()
    {
        var first=Profile.Default with { Address="192.0.2.1",VerifiedHostKey="fixture-one",PinnedHostKey=null,SessionHostKey=null };
        var changed=first with { Address="192.0.2.2",VerifiedHostKey=null,PinnedHostKey=first.VerifiedHostKey };
        var unverified=first with { VerifiedHostKey=null };
        var id=For(first,"working");
        if(id!=For(changed,"working") || id==For(first with { VerifiedHostKey="fixture-two" },"working")
            || id==For(first,"public") || id==For(first with { Name="other" },"working")
            || id==For(first with { Port=first.Port+1 },"working")
            || For(unverified,"public")==For(unverified with { Address=changed.Address },"public"))
            throw new InvalidOperationException("Ошибка изоляции истории подключения.");
    }
}

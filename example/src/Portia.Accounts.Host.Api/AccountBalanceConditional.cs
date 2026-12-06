using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cntryl.Portia;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Portia.Accounts.Common.Features.Accounts.Models;

namespace Portia.Accounts.Host.Api;

static class AccountBalanceConditional
{
    internal static IResult? Apply(HttpContext context, Result<AccountReadModel> result)
    {
        if (!result.IsSuccess)
            return null;

        var balance = result.Value;
        var representation = string.Create(CultureInfo.InvariantCulture, $"account-v1/{balance.AccountId}/{balance.BalanceCents:G29}");
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(Encoding.UTF8.GetBytes(representation), hash);
        var tag = new EntityTagHeaderValue($"\"{Convert.ToHexStringLower(hash[..16])}\"", isWeak: true);
        context.Response.GetTypedHeaders().ETag = tag;
        context.Response.Headers.CacheControl = "private, no-cache";

        foreach (var candidate in context.Request.GetTypedHeaders().IfNoneMatch)
        {
            if (candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(tag, useStrongComparison: false))
                return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        }

        return null;
    }
}

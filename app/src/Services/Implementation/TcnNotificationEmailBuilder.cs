using System.Net;
using System.Text;

namespace Services.Implementation;

/// <summary>
/// Builds the HTML body shared by TCN notification emails sent to the PA team.
/// All interpolated values are HTML-encoded.
/// </summary>
internal static class TcnNotificationEmailBuilder
{
    public const string UnsuccessfulNotificationIntro = "The following case had an unsuccessful oral notification:";
    public const string NoPhoneNumberIntro = "The following case was unable to attempt an oral notification, due to no phone number found";

    public static string Build(string intro, IReadOnlyList<string> headers, IReadOnlyList<string> values)
    {
        if (headers.Count != values.Count)
        {
            throw new ArgumentException("headers and values must have the same number of entries.");
        }

        var headerCells = new StringBuilder();
        foreach (var header in headers)
        {
            headerCells.Append("                <th>").Append(WebUtility.HtmlEncode(header)).AppendLine("</th>");
        }

        var valueCells = new StringBuilder();
        foreach (var value in values)
        {
            valueCells.Append("                <td>").Append(WebUtility.HtmlEncode(value)).AppendLine("</td>");
        }

        return $@"
<!DOCTYPE html>
<html>
<head>
    <style>
        body {{ font-family: Arial, sans-serif; }}
        .content {{ padding: 20px; }}
        table {{ border-collapse: collapse; width: 100%; }}
        th, td {{ border: 1px solid #ddd; padding: 8px; text-align: left; }}
        th {{ background-color: #f2f2f2; }}
    </style>
</head>
<body>
    <div class='content'>
        <p>{WebUtility.HtmlEncode(intro)}</p>

        <table>
            <tr>
{headerCells.ToString().TrimEnd()}
            </tr>
            <tr>
{valueCells.ToString().TrimEnd()}
            </tr>
        </table>
    </div>
</body>
</html>";
    }
}

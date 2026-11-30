using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.Lambda.CloudWatchEvents;
using Amazon.Lambda.SQSEvents;
using AWS.Lambda.Powertools.BatchProcessing;
using AWS.Lambda.Powertools.BatchProcessing.Sqs;
using AWS.Lambda.Powertools.Logging;
using Models.Event;
using Services.Interface;

namespace RtpbReceiveProcessor
{
    public class RtpbReceiveSqsRecordHandler(IRtpbReportingStorageService _rtpbReportingStorageService) : ISqsRecordHandler
    {
        private readonly JsonSerializerOptions _jsonSerializerOptions =
            new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        public async Task<RecordHandlerResult> HandleAsync(SQSEvent.SQSMessage record, CancellationToken cancellationToken)
        {
            Logger.LogInformation($"Processing record message: {record.MessageId}");

            var eventBridgeEvent =
                JsonSerializer.Deserialize<CloudWatchEvent<CloudEvent<RtpbReceiveEvent>>>(record.Body, _jsonSerializerOptions)
                ?? throw new Exception("Invalid RTPB Receive Event");
            var @event = eventBridgeEvent.Detail ?? throw new Exception("RTPB Receive Event detail is null");

            Logger.LogInformation($"Processing RtpbReceiveEvent for NavitusCorrelationId {@event.NavitusCorrelationId}");

            await _rtpbReportingStorageService.StoreRtpbTransactionAsync(@event);

            return RecordHandlerResult.None;
        }
    }
}

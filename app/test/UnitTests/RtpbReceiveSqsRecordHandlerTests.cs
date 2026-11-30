using System.Text.Json;
using Amazon.Lambda.CloudWatchEvents;
using Amazon.Lambda.SQSEvents;
using AWS.Lambda.Powertools.BatchProcessing;
using Models.Event;
using NSubstitute;
using RtpbReceiveProcessor;
using Services.Interface;
using Xunit;

namespace UnitTests
{
    public class RtpbReceiveSqsRecordHandlerTests
    {
        private readonly IRtpbReportingStorageService _mockStorageService;
        private readonly RtpbReceiveSqsRecordHandler _handler;

        public RtpbReceiveSqsRecordHandlerTests()
        {
            _mockStorageService = Substitute.For<IRtpbReportingStorageService>();
            _handler = new RtpbReceiveSqsRecordHandler(_mockStorageService);
        }

        [Fact]
        public async Task HandleAsync_WithRtpbReceiveEvent_ShouldStoreTransaction()
        {
            var cloudEvent = BuildCloudEvent(
                "11111111-2222-3333-4444-555555555555",
                "<Request>request-xml</Request>",
                "<Response>response-xml</Response>",
                "TestVendor"
            );
            var sqsMessage = new SQSEvent.SQSMessage { Body = WrapInEventBridge(cloudEvent) };

            var result = await _handler.HandleAsync(sqsMessage, CancellationToken.None);

            await _mockStorageService
                .Received(1)
                .StoreRtpbTransactionAsync(
                    Arg.Is<CloudEvent<RtpbReceiveEvent>>(e =>
                        e.NavitusCorrelationId == cloudEvent.NavitusCorrelationId
                        && e.Data.RequestXml == cloudEvent.Data.RequestXml
                        && e.Data.ResponseXml == cloudEvent.Data.ResponseXml
                        && e.Data.Vendor == cloudEvent.Data.Vendor
                    )
                );
            Assert.Equal(RecordHandlerResult.None, result);
        }

        [Fact]
        public async Task HandleAsync_WithNullBody_ShouldThrowException()
        {
            var sqsMessage = new SQSEvent.SQSMessage { Body = "null" };

            await Assert.ThrowsAsync<Exception>(() =>
                _handler.HandleAsync(sqsMessage, CancellationToken.None)
            );
        }

        [Fact]
        public async Task HandleAsync_WithMalformedJson_ShouldThrowException()
        {
            var sqsMessage = new SQSEvent.SQSMessage { Body = "not-json" };

            await Assert.ThrowsAsync<JsonException>(() =>
                _handler.HandleAsync(sqsMessage, CancellationToken.None)
            );
        }

        [Fact]
        public async Task HandleAsync_WithRtpbReceiveEvent_ShouldNotCallStorageServiceMoreThanOnce()
        {
            var sqsMessage = new SQSEvent.SQSMessage
            {
                Body = WrapInEventBridge(BuildCloudEvent("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")),
            };

            await _handler.HandleAsync(sqsMessage, CancellationToken.None);

            await _mockStorageService
                .Received(1)
                .StoreRtpbTransactionAsync(Arg.Any<CloudEvent<RtpbReceiveEvent>>());
        }

        [Fact]
        public async Task HandleAsync_WithNullDetail_ShouldThrowException()
        {
            var sqsMessage = new SQSEvent.SQSMessage
            {
                Body = "{\"detail-type\":\"RtpbReceiveEvent\",\"detail\":null}",
            };

            await Assert.ThrowsAsync<Exception>(() =>
                _handler.HandleAsync(sqsMessage, CancellationToken.None)
            );
        }

        private static string WrapInEventBridge(CloudEvent<RtpbReceiveEvent> cloudEvent) =>
            JsonSerializer.Serialize(
                new CloudWatchEvent<CloudEvent<RtpbReceiveEvent>>
                {
                    Id = Guid.NewGuid().ToString(),
                    DetailType = "RtpbReceiveEvent",
                    Source = "com.navitus.um",
                    Detail = cloudEvent,
                }
            );

        private static CloudEvent<RtpbReceiveEvent> BuildCloudEvent(
            string correlationId,
            string requestXml = "<req/>",
            string responseXml = "<res/>",
            string vendor = "TestVendor"
        ) =>
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Source = "test",
                Type = "test.rtpb.receive",
                Time = DateTimeOffset.UtcNow,
                NavitusCorrelationId = correlationId,
                Data = new RtpbReceiveEvent
                {
                    RequestXml = requestXml,
                    ResponseXml = responseXml,
                    RequestTimestamp = DateTimeOffset.UtcNow,
                    ResponseTimestamp = DateTimeOffset.UtcNow,
                    Vendor = vendor,
                },
            };
    }
}

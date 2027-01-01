import json
import os
from threading import Event, Timer
from unittest.mock import Mock
from uuid import uuid4

import boto3
import pytest
from botocore.config import Config
from botocore.exceptions import ClientError

from autoorg_core.messaging import (
    AdmissionDisposition as Result, BrokerMessage, MessagingInput, MessagingOutput, discover_provider,
)
from autoorg_messaging_aws import AwsMessagingProviderFactory, _AwsProvider


def source(queue):
    return MessagingInput("in", "cloud", "Event", "Actor", "External", {"queue": queue})


def output(**options):
    return MessagingOutput("out", "cloud", "Event", options)


message = BrokerMessage("logical", b'{"value":42}', {"trace": "abc"}, {}, "group")


@pytest.mark.parametrize("result,confirmed", [
    (Result.ACCEPT, False), (Result.RETRY, False), (Result.REJECT, True),
    (Result.REJECT, False), (RuntimeError(), False),
])
def test_settlement(result, confirmed):
    sqs = Mock()
    sqs.get_queue_url.return_value = {"QueueUrl": "url"}
    sqs.get_queue_attributes.return_value = {"Attributes": {
        "RedrivePolicy": json.dumps({"deadLetterTargetArn": "arn:aws:sqs:us-east-1:123456789012:dead"})
    }}
    sqs.send_message.return_value = {"MessageId": "sent"} if confirmed else {}
    sqs.receive_message.return_value = {"Messages": [{
        "MessageId": "external", "Body": "{}", "ReceiptHandle": "attempt",
        "MessageAttributes": {"data": {"BinaryValue": b"abc"}},
    }]}
    stop = Event()
    seen = []

    def admit(item):
        seen.append(item)
        stop.set()
        if isinstance(result, Exception):
            raise result
        return result

    _AwsProvider(sqs, Mock()).run(source("queue"), admit, stop)
    assert seen == [BrokerMessage("external", b"{}", {"data": "YWJj"}, {"MessageId": "external"})]
    if result is Result.ACCEPT or confirmed:
        sqs.delete_message.assert_called_once_with(QueueUrl="url", ReceiptHandle="attempt")
    else:
        sqs.delete_message.assert_not_called()
    if result is Result.REJECT:
        sqs.get_queue_url.assert_called_with(QueueName="dead", QueueOwnerAWSAccountId="123456789012")
        attrs = sqs.send_message.call_args.kwargs["MessageAttributes"]
        assert attrs["autoorg-id"]["StringValue"] == "external"
        assert attrs["data"] == {"BinaryValue": b"abc"}
    else:
        sqs.send_message.assert_not_called()


def test_throttling_and_stale_receipt_do_not_end_polling():
    sqs = Mock()
    sqs.get_queue_url.return_value = {"QueueUrl": "url"}
    sqs.get_queue_attributes.return_value = {"Attributes": {
        "RedrivePolicy": json.dumps({"deadLetterTargetArn": "arn:aws:sqs:us-east-1:123456789012:dead"})
    }}
    sqs.receive_message.side_effect = [
        ClientError({"Error": {"Code": "RequestThrottled"}}, "ReceiveMessage"),
        {"Messages": [{"Body": "{}", "MessageId": "id", "ReceiptHandle": "old"}]},
        ClientError({"Error": {"Code": "AccessDenied"}}, "ReceiveMessage"),
    ]
    sqs.delete_message.side_effect = ClientError({"Error": {"Code": "ReceiptHandleIsInvalid"}}, "DeleteMessage")
    stop = Mock()
    stop.is_set.return_value = False
    with pytest.raises(ClientError, match="AccessDenied"):
        _AwsProvider(sqs, Mock()).run(source("queue"), lambda _: Result.ACCEPT, stop)
    stop.wait.assert_called_once_with(2)
    sqs.delete_message.assert_called_once()


def test_discovery_fifo_and_confirmation():
    assert isinstance(discover_provider("aws"), AwsMessagingProviderFactory)
    sqs, sns = Mock(), Mock()
    provider = _AwsProvider(sqs, sns)
    sqs.get_queue_url.return_value = {"QueueUrl": "url"}
    sqs.send_message.return_value = {}
    with pytest.raises(RuntimeError, match="confirm"):
        provider.send(output(queue="q.fifo"), message)
    args = sqs.send_message.call_args.kwargs
    assert args["MessageGroupId"] == "group"
    assert args["MessageDeduplicationId"] == "ac7f39a1e0b7bcd03a4d2c83b773ae28ba3befa34bbfd0341e3fef15dfdfad84"
    assert args["MessageAttributes"]["autoorg-id"]["StringValue"] == "logical"
    assert args["MessageAttributes"]["trace"]["StringValue"] == "abc"
    with pytest.raises(ValueError, match="exactly one"):
        provider.send(output(queue="q", topic_arn="topic"), message)
    sqs.get_queue_attributes.return_value = {}
    with pytest.raises(ValueError, match="redrive"):
        provider.run(source("q"), Mock(), Event())
    sqs.receive_message.assert_not_called()
    provider.close()
    sqs.close.assert_called_once()
    sns.close.assert_called_once()


@pytest.mark.skipif(os.getenv("AUTOORG_TEST_MOTO") != "1", reason="requires local Moto")
def test_local_sns_sqs_retry_and_delete():
    session = boto3.Session(aws_access_key_id="test", aws_secret_access_key="test", region_name="us-east-1")
    config = Config(proxies={}, retries={"total_max_attempts": 1})
    sqs = session.client("sqs", endpoint_url="http://127.0.0.1:5019", config=config)
    sns = session.client("sns", endpoint_url="http://127.0.0.1:5019", config=config)
    provider = _AwsProvider(sqs, sns)
    name = "test" + uuid4().hex
    stop = Event()
    timeout = Timer(10, stop.set)
    topic = url = dlq = None
    try:
        def arn(queue_url):
            return sqs.get_queue_attributes(QueueUrl=queue_url, AttributeNames=["QueueArn"])["Attributes"]["QueueArn"]

        dlq = sqs.create_queue(QueueName=name + "-dlq")["QueueUrl"]
        url = sqs.create_queue(QueueName=name, Attributes={
            "VisibilityTimeout": "1",
            "RedrivePolicy": json.dumps({"deadLetterTargetArn": arn(dlq), "maxReceiveCount": 4}),
        })["QueueUrl"]
        topic = sns.create_topic(Name=name)["TopicArn"]
        sns.subscribe(TopicArn=topic, Protocol="sqs", Endpoint=arn(url), Attributes={"RawMessageDelivery": "true"})
        provider.send(output(topic_arn=topic), message)
        seen = []

        def admit(item):
            seen.append(item)
            if len(seen) == 1:
                return Result.RETRY
            stop.set()
            return Result.ACCEPT

        timeout.start()
        provider.run(source(name), admit, stop)
        assert len(seen) == 2
        assert seen[0].metadata["MessageId"] == seen[1].metadata["MessageId"]
        for item in seen:
            assert (item.id, item.body, item.headers, item.key) == ("logical", message.body, {"trace": "abc"}, "group")
        assert not sqs.receive_message(QueueUrl=url, WaitTimeSeconds=2).get("Messages")
        provider.send(output(queue=name), message)
        stop.clear()

        def reject(item):
            stop.set()
            return Result.REJECT

        provider.run(source(name), reject, stop)
        assert not sqs.receive_message(QueueUrl=url, WaitTimeSeconds=2).get("Messages")
        copy, = sqs.receive_message(QueueUrl=dlq, MessageAttributeNames=["All"])["Messages"]
        assert copy["Body"].encode() == message.body
        assert copy["MessageAttributes"]["autoorg-id"]["StringValue"] == "logical"
        assert copy["MessageAttributes"]["trace"]["StringValue"] == "abc"
    finally:
        timeout.cancel()
        if topic:
            sns.delete_topic(TopicArn=topic)
        if url:
            sqs.delete_queue(QueueUrl=url)
        if dlq:
            sqs.delete_queue(QueueUrl=dlq)
        provider.close()

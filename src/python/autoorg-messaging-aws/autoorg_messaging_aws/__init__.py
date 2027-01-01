"""Amazon SQS and SNS transport for AutoOrg."""
import base64
import hashlib
import json
import logging
from collections.abc import Callable, Mapping
from threading import Event
from typing import Any

import boto3
from botocore.config import Config
from botocore.exceptions import ClientError, ConnectionError, HTTPClientError

from autoorg_core.messaging import (
    AdmissionDisposition, BrokerMessage, MessagingConnection, MessagingInput, MessagingOutput,
)

_ID = "autoorg-id"
_KEY = "autoorg-key"
_log = logging.getLogger(__name__)


def _required(options: Mapping[str, str], name: str) -> str:
    value = options.get(name, "").strip()
    if not value:
        raise ValueError(f"Missing AWS messaging option '{name}'")
    return value


def _decode(item: dict[str, Any]) -> BrokerMessage:
    headers = {
        name: (attr["StringValue"] if "StringValue" in attr
               else base64.b64encode(attr["BinaryValue"]).decode("ascii"))
        for name, attr in item.get("MessageAttributes", {}).items()
    }
    metadata = {**item.get("Attributes", {}), "MessageId": item["MessageId"]}
    logical_id = headers.pop(_ID, "")
    key = headers.pop(_KEY, metadata.get("MessageGroupId"))
    return BrokerMessage(logical_id if logical_id.strip() else item["MessageId"],
                         item["Body"].encode(), headers, metadata, key)


class _AwsProvider:
    def __init__(self, sqs: Any, sns: Any):
        self._sqs = sqs
        self._sns = sns

    def _queue_url(self, options: Mapping[str, str]) -> str:
        return self._sqs.get_queue_url(QueueName=_required(options, "queue"))["QueueUrl"]

    def run(self, input: MessagingInput, admit: Callable[[BrokerMessage], AdmissionDisposition],
            stop: Event) -> None:
        if stop.is_set():
            return
        url = self._queue_url(input.options)
        attributes = self._sqs.get_queue_attributes(QueueUrl=url, AttributeNames=["RedrivePolicy"])
        if not attributes.get("Attributes", {}).get("RedrivePolicy"):
            raise ValueError("AWS input requires an SQS redrive policy for rejected messages")
        target = json.loads(attributes["Attributes"]["RedrivePolicy"])["deadLetterTargetArn"]
        owner, queue = target.split(":")[4:6]
        while not stop.is_set():
            try:
                response = self._sqs.receive_message(
                    QueueUrl=url, MaxNumberOfMessages=1, WaitTimeSeconds=2,
                    MessageAttributeNames=["All"], MessageSystemAttributeNames=["All"],
                )
            except (ConnectionError, HTTPClientError, ClientError) as exc:
                if isinstance(exc, ClientError):
                    status = exc.response.get("ResponseMetadata", {}).get("HTTPStatusCode", 0)
                    code = exc.response["Error"]["Code"]
                    if status < 500 and status not in (408, 429) and code not in (
                        "RequestThrottled", "Throttling", "ThrottlingException", "RequestTimeout",
                    ):
                        raise
                _log.warning("Transient SQS poll failure; retrying: %s", exc)
                stop.wait(2)
                continue
            for item in response.get("Messages", []):
                if stop.is_set():
                    return
                message = _decode(item)
                try:
                    disposition = admit(message)
                except Exception:
                    _log.exception("SQS admission failed for %s; leaving for retry", item["MessageId"])
                    continue
                if disposition is AdmissionDisposition.RETRY:
                    continue
                if disposition is AdmissionDisposition.REJECT:
                    if not self._dead_letter(owner, queue, item):
                        continue
                elif disposition is not AdmissionDisposition.ACCEPT:
                    raise ValueError("Invalid SQS admission disposition")
                try:
                    self._sqs.delete_message(QueueUrl=url, ReceiptHandle=item["ReceiptHandle"])
                except ClientError as exc:
                    error = exc.response["Error"]
                    if error["Code"] not in ("ReceiptHandleIsInvalid", "MessageNotInflight") and not (
                        error["Code"] == "InvalidParameterValue" and "expired" in error["Message"].lower()
                    ):
                        raise
                    _log.warning("SQS receipt expired for %s; settlement not confirmed", item["MessageId"])

    def _dead_letter(self, owner: str, queue: str, item: dict[str, Any]) -> bool:
        attrs = dict(item.get("MessageAttributes", {}))
        if len(attrs) < 10:
            attrs.setdefault(_ID, dict(DataType="String", StringValue=item["MessageId"]))
        fifo = {}
        if queue.endswith(".fifo"):
            fifo = dict(MessageGroupId=item["Attributes"]["MessageGroupId"], MessageDeduplicationId=item["MessageId"])
        try:
            url = self._sqs.get_queue_url(QueueName=queue, QueueOwnerAWSAccountId=owner)["QueueUrl"]
            result = self._sqs.send_message(QueueUrl=url, MessageBody=item["Body"], MessageAttributes=attrs, **fifo)
            if result.get("MessageId", "").strip():
                return True
            _log.error("Unconfirmed dead-letter transfer for %s; leaving for redrive", item["MessageId"])
        except (ConnectionError, HTTPClientError, ClientError):
            _log.exception("Dead-letter transfer failed for %s; leaving for redrive", item["MessageId"])
        return False

    def send(self, output: MessagingOutput, message: BrokerMessage) -> None:
        options = output.options
        if ("queue" in options) == ("topic_arn" in options):
            raise ValueError("AWS output requires exactly one of queue or topic_arn")
        if not message.id.strip() or _ID in message.headers or _KEY in message.headers:
            raise ValueError("AWS requires a message ID and reserves autoorg-id and autoorg-key")
        headers = {**message.headers, _ID: message.id}
        if message.key is not None:
            headers[_KEY] = message.key
        if len(headers) > 10:
            raise ValueError("AWS supports at most ten attributes including ID and key")
        attrs = {name: dict(DataType="String", StringValue=value) for name, value in headers.items()}
        body = message.body.decode()
        fifo = {}
        if _required(options, "queue" if "queue" in options else "topic_arn").endswith(".fifo"):
            if not message.key:
                raise ValueError("AWS FIFO requires a message key")
            fifo = dict(MessageGroupId=message.key, MessageDeduplicationId=hashlib.sha256(message.id.encode()).hexdigest())
        if "queue" in options:
            result = self._sqs.send_message(QueueUrl=self._queue_url(options), MessageBody=body,
                                            MessageAttributes=attrs, **fifo)
        else:
            result = self._sns.publish(TopicArn=_required(options, "topic_arn"), Message=body,
                                       MessageAttributes=attrs, **fifo)
        if not result.get("MessageId", "").strip():
            raise RuntimeError("AWS did not confirm the message")

    def close(self) -> None:
        self._sqs.close()
        self._sns.close()


class AwsMessagingProviderFactory:
    provider = "aws"

    def create(self, connection: MessagingConnection) -> _AwsProvider:
        session = boto3.Session(region_name=_required(connection.options, "region"))
        config = Config(connect_timeout=3, read_timeout=8, retries={"total_max_attempts": 2})
        return _AwsProvider(session.client("sqs", config=config), session.client("sns", config=config))

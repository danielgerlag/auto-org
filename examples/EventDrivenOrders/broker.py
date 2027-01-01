"""Provision local brokers and exercise the order bindings as an external client."""

import argparse
import json
import time
from contextlib import ExitStack
from uuid import uuid4


OUTPUTS = ("confirmed", "rejected")
DESTINATIONS = ("orders", *OUTPUTS)


class Kafka:
    config = {"bootstrap.servers": "localhost:9092", "broker.address.family": "v4"}

    def __init__(self, stack):
        self.stack = stack

    def setup(self):
        from confluent_kafka import KafkaError, KafkaException
        from confluent_kafka.admin import AdminClient, NewTopic

        admin = AdminClient(self.config)
        topics = [NewTopic(name, 4 if name == "orders" else 1, 1) for name in DESTINATIONS]
        for future in admin.create_topics(topics, request_timeout=4).values():
            try:
                future.result()
            except KafkaException as exc:
                if exc.args[0].code() != KafkaError.TOPIC_ALREADY_EXISTS:
                    raise
        metadata = admin.list_topics(timeout=3).topics
        for topic in topics:
            partitions = metadata[topic.topic].partitions
            if len(partitions) < topic.num_partitions or any(p.leader < 0 for p in partitions.values()):
                raise RuntimeError(f"{topic.topic} partitions not ready")

    def send(self, orders):
        from confluent_kafka import Producer

        producer = Producer({**self.config, "message.timeout.ms": 10000})
        errors = []

        def delivered(error, message):
            if error:
                errors.append(error)

        for body, headers in orders:
            producer.produce("orders", body, key=json.loads(body)["order"]["id"],
                             headers=headers, on_delivery=delivered)
        if producer.flush(12) or errors:
            raise RuntimeError(f"Kafka delivery not confirmed: {errors}")

    def results(self, deadline):
        from confluent_kafka import Consumer

        consumer = Consumer({**self.config, "group.id": "order-results", "auto.offset.reset": "earliest",
                             "enable.auto.commit": False})
        self.stack.callback(consumer.close)
        consumer.subscribe(list(OUTPUTS))
        while time.monotonic() < deadline:
            record = consumer.poll(0.5)
            if record is None:
                continue
            if record.error():
                raise RuntimeError(record.error())
            headers = {k: v.decode() for k, v in record.headers() or [] if k != "autoorg-id"}
            consumer.commit(message=record, asynchronous=False)
            yield record.topic(), json.loads(record.value()), headers


class Artemis:
    def __init__(self, stack):
        from proton.utils import BlockingConnection

        self.connection = BlockingConnection("amqp://artemis:artemis@127.0.0.1:15672",
                                             timeout=4, reconnect=False)
        stack.callback(self.connection.close)

    def setup(self):
        # Artemis provisions the anycast queues at startup via --queues.
        for name in DESTINATIONS:
            self.connection.create_sender(name).close()

    def send(self, orders):
        from proton import Message

        sender = self.connection.create_sender("orders")
        for body, headers in orders:
            sender.send(Message(id=uuid4().hex, durable=True, body=body, properties=headers))

    def results(self, deadline):
        from proton import Timeout

        receivers = {name: self.connection.create_receiver(name, credit=1) for name in OUTPUTS}
        while time.monotonic() < deadline:
            for name, receiver in receivers.items():
                try:
                    message = receiver.receive(timeout=0.2)
                except Timeout:
                    continue
                receiver.accept()
                body = message.body if isinstance(message.body, str) else bytes(message.body)
                yield name, json.loads(body), message.properties


class Sqs:
    def __init__(self, stack):
        import boto3
        from botocore.config import Config

        session = boto3.Session(region_name="us-east-1", aws_access_key_id="test", aws_secret_access_key="test")
        config = Config(connect_timeout=2, read_timeout=3, retries={"max_attempts": 0})
        endpoint = "http://127.0.0.1:5019"
        self.client = session.client("sqs", endpoint_url=endpoint, config=config)
        self.sns = session.client("sns", endpoint_url=endpoint, config=config)
        stack.callback(self.client.close)
        stack.callback(self.sns.close)

    def setup(self):
        dlq = self.client.create_queue(QueueName="orders-dlq")["QueueUrl"]
        attributes = self.client.get_queue_attributes(QueueUrl=dlq, AttributeNames=["QueueArn"])
        policy = {"deadLetterTargetArn": attributes["Attributes"]["QueueArn"], "maxReceiveCount": 5}
        url = self.client.create_queue(QueueName="orders", Attributes={
            "RedrivePolicy": json.dumps(policy), "VisibilityTimeout": "5",
        })["QueueUrl"]
        attrs = self.client.get_queue_attributes(QueueUrl=url, AttributeNames=["QueueArn"])
        topic = self.sns.create_topic(Name="incoming")["TopicArn"]
        self.sns.subscribe(TopicArn=topic, Protocol="sqs", Endpoint=attrs["Attributes"]["QueueArn"],
                           Attributes={"RawMessageDelivery": "true"})
        for name in OUTPUTS:
            self.client.create_queue(QueueName=name)

    def send(self, orders):
        topic = self.sns.create_topic(Name="incoming")["TopicArn"]
        for body, headers in orders:
            attrs = {k: {"DataType": "String", "StringValue": v} for k, v in headers.items()}
            self.sns.publish(TopicArn=topic, Message=body, MessageAttributes=attrs)

    def results(self, deadline):
        urls = {name: self.client.get_queue_url(QueueName=name)["QueueUrl"] for name in OUTPUTS}
        while time.monotonic() < deadline:
            for name, url in urls.items():
                response = self.client.receive_message(QueueUrl=url, MessageAttributeNames=["All"])
                for item in response.get("Messages", []):
                    headers = {k: v["StringValue"] for k, v in item.get("MessageAttributes", {}).items()
                               if k != "autoorg-id"}
                    self.client.delete_message(QueueUrl=url, ReceiptHandle=item["ReceiptHandle"])
                    yield name, json.loads(item["Body"]), headers
            time.sleep(0.1)


class AzureStorage:
    def __init__(self, stack):
        from azure.storage.queue import QueueClient

        self.queues = {
            name: stack.enter_context(QueueClient.from_connection_string(
                "UseDevelopmentStorage=true", name, connection_timeout=2, read_timeout=3, retry_total=0))
            for name in (*DESTINATIONS, "orders-poison")
        }

    def setup(self):
        from azure.core.exceptions import ResourceExistsError

        for queue in self.queues.values():
            try:
                queue.create_queue()
            except ResourceExistsError:
                pass

    def send(self, orders):
        for body, headers in orders:
            envelope = {"id": uuid4().hex, "body": body, "headers": headers}
            self.queues["orders"].send_message(json.dumps(envelope))

    def results(self, deadline):
        while time.monotonic() < deadline:
            for name in OUTPUTS:
                queue = self.queues[name]
                message = queue.receive_message()
                if message:
                    envelope = json.loads(message.content)
                    queue.delete_message(message)
                    yield name, json.loads(envelope["body"]), envelope["headers"]
            time.sleep(0.1)


BROKERS = {"kafka": Kafka, "amqp": Artemis, "aws": Sqs, "azure-storage": AzureStorage}


def setup(factory, timeout):
    deadline = time.monotonic() + timeout
    while True:
        try:
            with ExitStack() as stack:
                factory(stack).setup()
            print("Ready:", *DESTINATIONS)
            return
        except Exception as exc:
            if time.monotonic() >= deadline:
                raise SystemExit(f"Broker not ready: {exc}") from exc
            time.sleep(1)


def order(order_id, amount, trace):
    body = json.dumps({"order": {"id": order_id, "amount": str(amount)}})
    return body, {"trace-id": trace, "input-only": "must-not-forward"}


def check(broker, count, timeout):
    run = uuid4().hex
    expected = {}
    orders = []
    for index in range(count):
        order_id = f"ord-{run}-{index}"
        trace = f"trace-{run}-{index}"
        amount = 42 if index % 2 == 0 else 0
        status = "confirmed" if amount > 0 else "rejected"
        orders.append(order(order_id, amount, trace))
        expected[order_id] = (status, {"order": {"id": order_id}, "status": status}, {"trace-id": trace})
    broker.send(orders)
    for result in broker.results(time.monotonic() + timeout):
        order_id = result[1]["order"]["id"]
        if order_id not in expected:
            continue
        if result != expected[order_id]:
            raise SystemExit(f"Expected {expected[order_id]}, received {result}")
        if count <= 2:
            print(json.dumps({"destination": result[0], "body": result[1], "headers": result[2]}))
        del expected[order_id]
        if not expected:
            print(f"Verified {count} orders (run {run})")
            return
    raise SystemExit(f"Timed out waiting for {len(expected)} results, including {next(iter(expected))}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("profile", choices=BROKERS)
    commands = parser.add_subparsers(dest="command", required=True)
    send = commands.add_parser("send")
    send.add_argument("--order-id", default="ord-1")
    send.add_argument("--amount", type=int, default=42)
    send.add_argument("--trace", default="trace-1")
    for name in ("setup", "receive", "check"):
        command = commands.add_parser(name)
        command.add_argument("--timeout", type=int, default=60, help="wait in seconds (default: 60)")
        if name != "setup":
            command.add_argument("--count", type=int, default=2 if name == "check" else 1)
    args = parser.parse_args()
    if getattr(args, "count", 1) < 1 or getattr(args, "timeout", 1) < 1:
        parser.error("count and timeout must be positive")
    factory = BROKERS[args.profile]
    if args.command == "setup":
        return setup(factory, args.timeout)
    with ExitStack() as stack:
        broker = factory(stack)
        if args.command == "send":
            broker.send([order(args.order_id, args.amount, args.trace)])
            print(f"Sent {args.order_id}")
        elif args.command == "check":
            check(broker, args.count, args.timeout)
        else:
            for name, body, headers in broker.results(time.monotonic() + args.timeout):
                print(json.dumps({"destination": name, "body": body, "headers": headers}), flush=True)
                args.count -= 1
                if not args.count:
                    return
            raise SystemExit(f"Timed out waiting for {args.count} more results")


if __name__ == "__main__":
    main()

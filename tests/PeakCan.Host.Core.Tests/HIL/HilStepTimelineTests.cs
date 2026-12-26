using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL.StepExecutor;
using PeakCan.Host.Core.Tests.HIL.Fakes;

namespace PeakCan.Host.Core.Tests.HIL;

public sealed class HilStepTimelineTests
{
    private static CanFrame Frame(ushort handle, ulong time) =>
        new(new CanId(0x100, FrameFormat.Standard), new byte[] { 12 }, FrameFlags.None,
            new ChannelId(handle), new Timestamp(time));

    [Fact]
    public async Task Nested_steps_use_final_result_ordinals_and_only_their_own_bus_clock()
    {
        var ctx = Substitute.For<IAssertionContext, IHasFrameSink>();
        var binding = (IHasFrameSink)ctx;
        binding.GetStepHandle(null).Returns((ushort)0x52);
        var factory = Substitute.For<IHilFrameSinkFactory>();
        using var sink = Substitute.For<IHilFrameSink>();
        var timeline = new HilStepTimeline();
        sink.Timeline.Returns(timeline);
        factory.Create("case", 0).Returns(sink);
        var step = TestCaseStep.Create(new AssertSignalStep("Speed", "100", "0"));
        var repeat = TestCaseStep.Create(new RepeatStep(RepeatMode.Fixed, "2", null, [step], "4"));
        var test = new TestCase("id", "case", "", null, [TestCaseStep.Create(new CommentStep("skip")), repeat],
            null, [], 0, null);
        var suite = new TestSuite("suite", [test], [], [], new TestSuiteConfig(), 0);
        var exec = Substitute.For<IStepExecutor>();
        exec.Kind.Returns(TestCaseStepKind.AssertSignal);
        ulong tick = 0;
        exec.ExecuteAsync(Arg.Any<TestCaseStep>(), ctx, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            timeline.Observe(Frame(0x52, tick));
            timeline.Observe(Frame(0x52, tick + 5));
            timeline.Observe(Frame(0x51, 9_000_000 + tick));
            tick += 10;
            return Task.FromResult(new StepResult(0, exec.Kind, null, StepStatus.Passed, null, null, null, 0));
        });
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), [exec]);
        var result = await engine.ExecuteAsync(suite, ctx, new TestSuiteConfig(), null, factory);
        Assert.True(result.CaseResults[0].Passed);
        var entries = timeline.Steps!;
        Assert.DoesNotContain(0, entries.Keys);
        Assert.Equal(new HilStepTiming(0x52, 0, 5, true), entries[2]);
        Assert.Equal(new HilStepTiming(0x52, 5, 15), entries[3]);
        Assert.Equal(new HilStepTiming(0x52, 0, 15, true), entries[1]);
    }

    [Fact]
    public async Task A_recorded_request_keeps_send_and_callback_clocks_separate_from_the_bus_stamp()
    {
        var ctx = new FakeAssertionContext();
        var factory = Substitute.For<IHilFrameSinkFactory>();
        using var sink = Substitute.For<IHilFrameSink>();
        var timeline = new HilStepTimeline();
        sink.Timeline.Returns(timeline);
        factory.Create("round", 0).Returns(sink);
        var response = Frame(0x52, 988001);
        var send = TestCaseStep.Create(new SendFrameStep(response.Id, [0x20], false, false));
        var requestId = new CanId(0x201, FrameFormat.Standard);
        var request = TestCaseStep.Create(new AssertResponseTimeStep(requestId, response.Id, "1000"));
        var test = new TestCase("a", "round", "", null, [send, request], null, [], 0, null);
        var suite = new TestSuite("suite", [test], [], [], new TestSuiteConfig(), 0);
        ctx.OnSend = frame =>
        {
            var isRequest = frame.Id == requestId;
            timeline.Observe(isRequest ? response : Frame(0x52, 980000));
            if (isRequest) ctx.PushFrame(response);
        };
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), [new SendFrameStepExecutor(), new AssertResponseTimeStepExecutor()]);
        var result = await engine.ExecuteAsync(suite, ctx, new TestSuiteConfig(), null, factory);
        Assert.True(result.CaseResults[0].Passed);
        Assert.True(timeline.Steps![0].Traffic!.SendUs >= 0);
        Assert.Null(timeline.Steps[0].Traffic!.Response);
        var observation = timeline.Steps[1].Traffic!;
        Assert.Equal(response.Id.Raw, observation.Id);
        Assert.Equal(requestId.Raw, observation.Response!.RequestId);
        Assert.Equal(988001UL, observation.Response.TimestampUs);
        Assert.Equal(0x52, observation.Response.Handle);
        Assert.InRange(observation.Response.AfterUs, 0, observation.SendUs!.Value);
    }

    [Fact]
    public void Missing_ambiguous_and_rewound_bus_clocks_cannot_anchor_a_step()
    {
        var timeline = new HilStepTimeline();
        var result = new StepResult(0, TestCaseStepKind.Delay, null, StepStatus.Passed, null, null, null, 0);
        timeline.Observe(Frame(0x52, 100));
        timeline.Observe(Frame(0x51, 900));
        timeline.Begin(null).End(result);
        timeline.Begin(0x53).End(result);
        var stamp = timeline.Begin(0x52);
        timeline.Observe(Frame(0x52, 80));
        timeline.Observe(Frame(0x52, 200));
        stamp.End(result);
        timeline.Complete([result]);
        Assert.Null(timeline.Steps);
    }
}

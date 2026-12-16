// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>PMX rig semantics at the format/domain boundary, independent of GUI and GPU objects.</summary>
public static class PmxCharacterRigAdapter
{
    public static CharacterRig Convert(PmxModel model,SceneSnapshot rest)
    {
        var features=UnsupportedRigFeatures.None;
        if(model.Bones.Any(b=>b.Flags.HasFlag(PmxBoneFlags.DeformOuterParent)))features|=UnsupportedRigFeatures.ExternalParent;
        if(model.RigidBodies.Count!=0)features|=UnsupportedRigFeatures.Physics;
        RigBone Bone(PmxBone b)
        {
            bool rotate=b.Flags.HasFlag(PmxBoneFlags.AppendRotate),translate=b.Flags.HasFlag(PmxBoneFlags.AppendTranslate);
            AppendTransform? append=rotate||translate?new(b.AppendBoneIndex,b.AppendWeight,b.Flags.HasFlag(PmxBoneFlags.AppendLocal),rotate,translate):null;
            IkDefinition? ik=b.Flags.HasFlag(PmxBoneFlags.Ik)?CreateIk(b):null;
            return new(b.Name,b.Position,b.ParentIndex,b.DeformDepth,b.Flags.HasFlag(PmxBoneFlags.DeformAfterPhysics),append,ik,
                b.Flags.HasFlag(PmxBoneFlags.FixedAxis)?b.FixedAxis:null);
        }
        int boneCount=model.Bones.Count;
        return new(model.Bones.Select(Bone),rest.Vertices.ToArray(),model.Vertices.Select(v=>CreateBinding(v,boneCount)),
            features,BoneEvaluationSchedule.Mmd);
    }

    private static SkinBinding CreateBinding(PmxVertex v,int boneCount)
    {
        var kind=(SkinningKind)v.WeightType;
        if(!Enum.IsDefined(kind))return RawBinding(kind,v);

        int slots=kind switch
        {
            SkinningKind.Bdef1=>1,
            SkinningKind.Bdef4 or SkinningKind.Qdef=>4,
            _=>2,
        };

        Span<int> bones=stackalloc int[4];
        Span<float> weights=stackalloc float[4];
        for(int slot=0;slot<4;slot++)
        {
            bones[slot]=v.BoneIndices[slot];
            weights[slot]=v.BoneWeights[slot];
            if(!float.IsFinite(weights[slot])||bones[slot]<-1||bones[slot]>=boneCount)
                return RawBinding(kind,v);
            if(slot>=slots&&weights[slot]!=0f)
                return RawBinding(kind,v);
        }

        if(kind==SkinningKind.Sdef&&(!Finite(v.SdefC)||!Finite(v.SdefR0)||!Finite(v.SdefR1)))
            return RawBinding(kind,v);

        bool alreadyValid=true;
        double rawTotal=0;
        for(int slot=0;slot<slots;slot++)
        {
            float w=weights[slot];
            if(w<0f||w>1f||(w>0f&&bones[slot]<0))
                alreadyValid=false;
            rawTotal+=w;
        }
        if(alreadyValid&&Math.Abs(rawTotal-1.0)<=.0001)
            return RawBinding(kind,v);

        // PMX 2.0/2.1 does not guarantee BDEF4/QDEF weight sums equal 1.0, and real-world PMX models
        // may carry residual weights on unassigned (-1) slots, slight [0, 1] overshoot, or zero-weight vertices.
        double total=0;
        int firstValidBone=-1;
        for(int slot=0;slot<slots;slot++)
        {
            int bone=bones[slot];
            if(bone>=0)
            {
                if(firstValidBone<0)firstValidBone=bone;
                if(weights[slot]>0f)
                    total+=weights[slot];
                else
                    weights[slot]=0f;
            }
            else
            {
                weights[slot]=0f;
            }
        }

        if(total>0.0&&double.IsFinite(total))
        {
            // A degenerate SDEF vertex with a missing (-1) bone has only one valid bone; bind it as BDEF1.
            if(kind==SkinningKind.Sdef&&(bones[0]<0||bones[1]<0))
            {
                int singleBone=bones[0]>=0?bones[0]:bones[1];
                return new(SkinningKind.Bdef1,singleBone,-1,-1,-1,new(1f,0f,0f,0f));
            }

            for(int slot=0;slot<slots;slot++)
                weights[slot]=weights[slot]>0f?Math.Clamp((float)(weights[slot]/total),0f,1f):0f;

            double normalizedSum=(double)weights[0]+weights[1]+weights[2]+weights[3];
            if(Math.Abs(normalizedSum-1.0)<=.0001)
                return new(kind,bones[0],bones[1],bones[2],bones[3],
                    new(weights[0],weights[1],weights[2],weights[3]),v.SdefC,v.SdefR0,v.SdefR1);
        }

        if(boneCount>0)
        {
            int fallbackBone=firstValidBone>=0?firstValidBone:0;
            return new(SkinningKind.Bdef1,fallbackBone,-1,-1,-1,new(1f,0f,0f,0f));
        }

        return RawBinding(kind,v);
    }

    private static SkinBinding RawBinding(SkinningKind kind,PmxVertex v) => new(
        kind,v.BoneIndices[0],v.BoneIndices[1],v.BoneIndices[2],v.BoneIndices[3],
        new(v.BoneWeights[0],v.BoneWeights[1],v.BoneWeights[2],v.BoneWeights[3]),
        v.SdefC,v.SdefR0,v.SdefR1);

    private static bool Finite(Vector3 v) => float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);

    private static IkDefinition CreateIk(PmxBone bone)
    {
        // Validate the raw values before normalization; scaling or the original ushort storage
        // must not hide values outside the existing evaluator's safety budget.
        var raw=new IkDefinition(bone.IkTargetBoneIndex,bone.IkIterationCount,bone.IkLimit,
            bone.IkLinks.Select(link=>new IkLinkDefinition(link.BoneIndex,
                link.EnableLimit?link.LimitMin:null,link.EnableLimit?link.LimitMax:null)));
        float angle=raw.AngleLimit*.25f;
        int iterations=raw.Iterations;
        // Original 9.32 PMX loader, RVA ACFAD-AD018: quarter the angle, then raise the
        // iteration minimum using single-precision pi (bits 0x40490fd8), capped at 360.
        // Its zero-angle branch skips the division; a raw zero iteration count is still raised.
        if(angle!=0)
            iterations=Math.Max(iterations,(int)MathF.Min(360f,3.141592025756836f/angle));
        return new(raw.TargetBoneIndex,iterations,angle,raw.Links,raw.AnglePolicy);
    }
}
